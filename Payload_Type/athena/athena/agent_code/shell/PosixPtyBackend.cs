using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Agent.ShellInternal
{
    [UnsupportedOSPlatform("windows")]
    internal sealed class PosixPtyBackend : IShellSessionBackend
    {
        private const int ReadBufferSize = 4096;
        private const int MaxUtf8CarryBytes = 4;
        private const int ReaderDrainTimeoutMs = 2000;
        private const int GracefulExitTimeoutMs = 150;
        private const int StopWaitTimeoutMs = 1000;
        private const int ReaderPollTimeoutMs = 250;
        private const int WritePollTimeoutMs = 100;
        private const int MaxWriteEagainWaits = 5;
        private const int SignalExitCodeBase = 128;
        private const string DefaultTerm = "xterm-256color";

        private readonly ShellStartOptions _options;
        private readonly object _writeLock = new();

        private int _masterFd = -1;
        private int _wakePipeReadFd = -1;
        private int _wakePipeWriteFd = -1;
        private int _childPid;
        private Task? _readerTask;
        private Task? _waiterTask;
        private int _exitCode;
        private int _stopping;
        private int _stopped;
        private int _waiterExited;
        private int _readerExited;
        private int _disposed;

        public int ProcessId { get; private set; }
        public bool IsPty => true;

        public PosixPtyBackend(ShellStartOptions options)
        {
            _options = options;
        }

        public unsafe void Start(Action<ReadOnlySpan<byte>> onOutput, Action<int> onExited)
        {
            ArgumentNullException.ThrowIfNull(onOutput);
            ArgumentNullException.ThrowIfNull(onExited);

            string[] args = PtyStreamHelpers.ParsePosixCommandLine(_options.Command);
            if (args.Length == 0)
            {
                throw new ArgumentException("Shell command cannot be empty.");
            }

            int masterFd;
            byte[] slavePathBytes;
            IntPtr actions = IntPtr.Zero;
            IntPtr attr = IntPtr.Zero;
            bool actionsInitialized = false;
            bool attrInitialized = false;
            IntPtr[]? argvAlloc = null;
            IntPtr[]? envpAlloc = null;

            // Serialize openpty + FD_CLOEXEC marking + posix_spawnp across concurrent
            // sessions: without close-on-exec (and this lock), a concurrent
            // posix_spawnp inherits another session's master/slave descriptors and
            // keeps the PTY from ever reaching EOF/EIO.
            lock (PosixPtyNative.FdInheritLock)
            {
                int slaveFd;
                if (!PosixPtyNative.TryOpenPty(_options.Cols, _options.Rows, out masterFd, out slaveFd, out int openErrno))
                {
                    throw new PtyUnavailableException($"openpty failed (errno: {openErrno}).");
                }

                try
                {
                    PosixPtyNative.SetCloexec(masterFd);
                    PosixPtyNative.SetCloexec(slaveFd);
                    CreateWakePipe();

                    slavePathBytes = ResolveSlavePath(slaveFd);
                    actions = AllocZeroed(PosixPtyNative.SpawnObjectBufferSize);
                    attr = AllocZeroed(PosixPtyNative.SpawnObjectBufferSize);

                    int initRc = PosixPtyNative.posix_spawn_file_actions_init(actions);
                    ThrowIfSpawnError(initRc, "posix_spawn_file_actions_init");
                    actionsInitialized = true;

                    initRc = PosixPtyNative.posix_spawnattr_init(attr);
                    ThrowIfSpawnError(initRc, "posix_spawnattr_init");
                    attrInitialized = true;

                    short spawnFlags = OperatingSystem.IsMacOS()
                        ? PosixPtyNative.MacOsSpawnSetSid
                        : PosixPtyNative.LinuxSpawnSetSid;
                    ThrowIfSpawnError(PosixPtyNative.posix_spawnattr_setflags(attr, spawnFlags), "posix_spawnattr_setflags");

                    fixed (byte* pSlavePath = slavePathBytes)
                    {
                        ThrowIfSpawnError(PosixPtyNative.posix_spawn_file_actions_addclose(actions, masterFd), "addclose(master)");
                        ThrowIfSpawnError(PosixPtyNative.posix_spawn_file_actions_addclose(actions, slaveFd), "addclose(slave)");
                        ThrowIfSpawnError(
                            PosixPtyNative.posix_spawn_file_actions_addopen(actions, 0, pSlavePath, PosixPtyNative.ORdwr, 0),
                            "addopen(stdin)");
                        ThrowIfSpawnError(PosixPtyNative.posix_spawn_file_actions_adddup2(actions, 0, 1), "adddup2(stdout)");
                        ThrowIfSpawnError(PosixPtyNative.posix_spawn_file_actions_adddup2(actions, 0, 2), "adddup2(stderr)");
                    }

                    argvAlloc = BuildNullTerminatedUtf8Array(args);
                    envpAlloc = BuildNullTerminatedUtf8Array(BuildEnvironmentEntries());

                    int spawnResult;
                    int childPid;
                    fixed (IntPtr* pArgv = argvAlloc)
                    fixed (IntPtr* pEnvp = envpAlloc)
                    {
                        spawnResult = PosixPtyNative.posix_spawnp(
                            out childPid,
                            (byte*)argvAlloc[0],
                            actions,
                            attr,
                            pArgv,
                            pEnvp);
                    }

                    if (spawnResult != 0)
                    {
                        CloseFd(ref masterFd);
                        throw new Win32Exception(spawnResult, $"posix_spawnp failed for '{args[0]}' (errno: {spawnResult}).");
                    }

                    _childPid = childPid;
                    ProcessId = childPid;

                    // Non-blocking master so the reader can wait in poll() instead of a
                    // read() that never unblocks when job-control descendants hold the slave.
                    SetNonBlocking(masterFd);
                    _masterFd = masterFd;
                    masterFd = -1;
                }
                finally
                {
                    CloseFd(ref slaveFd);
                    if (masterFd >= 0)
                    {
                        CloseFd(ref masterFd);
                    }

                    if (Volatile.Read(ref _masterFd) < 0 && Volatile.Read(ref _wakePipeReadFd) >= 0)
                    {
                        // Startup failed before the master was claimed: release the wake pipe too.
                        CloseWakePipe();
                    }

                    if (actionsInitialized)
                    {
                        PosixPtyNative.posix_spawn_file_actions_destroy(actions);
                    }

                    if (attrInitialized)
                    {
                        PosixPtyNative.posix_spawnattr_destroy(attr);
                    }

                    FreeHGlobalIfNonZero(actions);
                    FreeHGlobalIfNonZero(attr);
                    FreeUtf8Array(argvAlloc);
                    FreeUtf8Array(envpAlloc);
                }
            }

            _readerTask = Task.Factory.StartNew(
                () => ReadOutputLoop(onOutput),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            _waiterTask = Task.Factory.StartNew(
                () => WaitForExitLoop(onExited),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        public unsafe void Write(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            lock (_writeLock)
            {
                int fd = Volatile.Read(ref _masterFd);
                if (fd < 0)
                {
                    return;
                }

                fixed (byte* pData = data)
                {
                    int offset = 0;
                    int eagainWaits = 0;
                    while (offset < data.Length)
                    {
                        nint written = PosixPtyNative.write(fd, pData + offset, (nuint)(data.Length - offset));
                        if (written > 0)
                        {
                            offset += (int)written;
                            continue;
                        }

                        if (written == -1)
                        {
                            int errno = Marshal.GetLastPInvokeError();
                            if (errno == PosixPtyNative.Eintr)
                            {
                                continue;
                            }

                            // The master is non-blocking: briefly wait for writability
                            // instead of dropping the rest of the input on EAGAIN.
                            if (errno == PosixPtyNative.Eagain &&
                                eagainWaits < MaxWriteEagainWaits &&
                                WaitForWritable(fd, WritePollTimeoutMs))
                            {
                                eagainWaits++;
                                continue;
                            }
                        }

                        break;
                    }
                }
            }
        }

        public void Resize(short cols, short rows)
        {
            if (!OperatingSystem.IsLinux() || Volatile.Read(ref _stopping) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            int fd = Volatile.Read(ref _masterFd);
            if (fd < 0)
            {
                return;
            }

            var winSize = new PosixPtyNative.Winsize
            {
                ws_col = (ushort)cols,
                ws_row = (ushort)rows,
            };
            PosixPtyNative.ioctl(fd, PosixPtyNative.LinuxTiocswinsz, ref winSize);
        }

        public int Stop()
        {
            if (Interlocked.Exchange(ref _stopped, 1) == 1)
            {
                return Volatile.Read(ref _exitCode);
            }

            Interlocked.Exchange(ref _stopping, 1);

            // Only the waiter clears _childPid (right after waitpid reaps the child).
            // Taking it here instead would make the waiter skip waitpid entirely,
            // leaving a zombie and reporting exit code 0. A live value is always
            // safe to signal: an unreaped child (alive or zombie) cannot be a
            // recycled PID.
            int pid = Volatile.Read(ref _childPid);
            if (pid > 0)
            {
                SendSignal(pid, PosixPtyNative.SigHup);
                if (!WaitForTask(_waiterTask, GracefulExitTimeoutMs) && Volatile.Read(ref _childPid) == pid)
                {
                    // Still unreaped (the waiter clears it on reap), so the PID is live.
                    SendSignal(pid, PosixPtyNative.SigKill);
                }
            }

            if (Volatile.Read(ref _waiterExited) == 0)
            {
                // Skip when the waiter already exited (or when we are ON the waiter
                // task via the onExited -> Dispose chain) to avoid self-waiting.
                WaitForTask(_waiterTask, StopWaitTimeoutMs);
            }

            WriteWakePipe();
            if (Volatile.Read(ref _readerExited) == 0)
            {
                WaitForTask(_readerTask, StopWaitTimeoutMs);
            }

            CloseTerminalFds();
            return Volatile.Read(ref _exitCode);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Stop();
        }

        private unsafe void ReadOutputLoop(Action<ReadOnlySpan<byte>> onOutput)
        {
            byte[] buffer = new byte[ReadBufferSize + MaxUtf8CarryBytes];
            int carry = 0;
            PosixPtyNative.PollFd* fds = stackalloc PosixPtyNative.PollFd[2];

            while (true)
            {
                int masterFd = Volatile.Read(ref _masterFd);
                int wakeFd = Volatile.Read(ref _wakePipeReadFd);
                if (masterFd < 0 || wakeFd < 0)
                {
                    break;
                }

                fds[0] = new PosixPtyNative.PollFd { fd = masterFd, events = PosixPtyNative.PollIn, revents = 0 };
                fds[1] = new PosixPtyNative.PollFd { fd = wakeFd, events = PosixPtyNative.PollIn, revents = 0 };

                int ready = PosixPtyNative.poll(fds, 2, ReaderPollTimeoutMs);
                if (ready == -1)
                {
                    if (Marshal.GetLastPInvokeError() == PosixPtyNative.Eintr)
                    {
                        continue;
                    }

                    break;
                }

                if (ready == 0)
                {
                    continue;
                }

                short wakeEvents = fds[1].revents;
                if ((wakeEvents & PosixPtyNative.PollIn) != 0)
                {
                    DrainWakePipe(wakeFd);
                }

                if ((wakeEvents & (PosixPtyNative.PollHup | PosixPtyNative.PollErr | PosixPtyNative.PollNval)) != 0)
                {
                    // The wake pipe is being torn down: terminal cleanup is in progress.
                    break;
                }

                if ((wakeEvents & PosixPtyNative.PollIn) != 0 &&
                    (Volatile.Read(ref _stopping) != 0 || Volatile.Read(ref _waiterExited) != 0))
                {
                    break;
                }

                if (fds[0].revents != 0)
                {
                    nint bytesRead;
                    int errno = 0;
                    fixed (byte* pBuf = buffer)
                    {
                        bytesRead = PosixPtyNative.read(masterFd, pBuf + carry, ReadBufferSize);
                        if (bytesRead == -1)
                        {
                            errno = Marshal.GetLastPInvokeError();
                        }
                    }

                    if (bytesRead > 0)
                    {
                        int total = carry + (int)bytesRead;
                        (_, carry) = PtyStreamHelpers.FlushUtf8Chunk(buffer, total, onOutput);
                        continue;
                    }

                    if (bytesRead == -1)
                    {
                        if (errno == PosixPtyNative.Eintr)
                        {
                            continue;
                        }

                        // A spurious wakeup (non-blocking read, no data); keep polling
                        // unless the slave side is gone (POLLHUP) and drained.
                        if (errno == PosixPtyNative.Eagain &&
                            (fds[0].revents & PosixPtyNative.PollHup) == 0)
                        {
                            continue;
                        }
                    }

                    // EOF (0) or EIO: the slave side is closed.
                    break;
                }
            }

            if (carry > 0)
            {
                onOutput(buffer.AsSpan(0, carry));
            }

            Volatile.Write(ref _readerExited, 1);
        }

        private void WaitForExitLoop(Action<int> onExited)
        {
            int status = 0;
            int pid = Volatile.Read(ref _childPid);
            if (pid > 0)
            {
                while (true)
                {
                    int rc = PosixPtyNative.waitpid(pid, out status, 0);
                    if (rc >= 0)
                    {
                        break;
                    }

                    if (Marshal.GetLastPInvokeError() != PosixPtyNative.Eintr)
                    {
                        break;
                    }
                }

                // Atomically release the PID so Stop() can never signal a reaped
                // (and possibly reused) PID.
                Interlocked.Exchange(ref _childPid, 0);
            }

            int signal = status & 0x7F;
            int exitCode = signal == 0 ? (status >> 8) & 0xFF : SignalExitCodeBase + signal;
            Volatile.Write(ref _exitCode, exitCode);
            Volatile.Write(ref _waiterExited, 1);

            // Job-control descendants (PGID != child) may still hold the slave FD,
            // which keeps the master read from EOF: signal the PTY's foreground
            // process group so they exit and release the slave.
            SignalForegroundProcessGroup();

            if (!WaitForTask(_readerTask, ReaderDrainTimeoutMs))
            {
                // Closing the master does not unblock a reader blocked on this PTY on
                // Linux, so explicitly wake it through the pipe before giving up.
                WriteWakePipe();
                WaitForTask(_readerTask, StopWaitTimeoutMs);
            }

            CloseTerminalFds();
            onExited(exitCode);
        }

        private void CloseTerminalFds()
        {
            CloseMasterFd();
            CloseWakePipe();
        }

        private void CloseMasterFd()
        {
            lock (_writeLock)
            {
                int fd = Interlocked.Exchange(ref _masterFd, -1);
                if (fd >= 0)
                {
                    PosixPtyNative.close(fd);
                }
            }
        }

        private void SignalForegroundProcessGroup()
        {
            int fd = Volatile.Read(ref _masterFd);
            if (fd < 0)
            {
                return;
            }

            int pgid = PosixPtyNative.tcgetpgrp(fd);
            if (pgid > 0)
            {
                PosixPtyNative.kill(-pgid, PosixPtyNative.SigHup);
            }
        }

        private unsafe void CreateWakePipe()
        {
            int* fds = stackalloc int[2];
            if (PosixPtyNative.pipe(fds) != 0)
            {
                throw new PtyUnavailableException($"pipe failed (errno: {Marshal.GetLastPInvokeError()}).");
            }

            PosixPtyNative.SetCloexec(fds[0]);
            PosixPtyNative.SetCloexec(fds[1]);
            SetNonBlocking(fds[0]);
            SetNonBlocking(fds[1]);
            _wakePipeReadFd = fds[0];
            _wakePipeWriteFd = fds[1];
        }

        private unsafe void WriteWakePipe()
        {
            int fd = Volatile.Read(ref _wakePipeWriteFd);
            if (fd < 0)
            {
                return;
            }

            // Non-blocking single byte; EAGAIN means the reader already has pending
            // wake data and EPIPE means the reader side is already gone.
            byte b = 1;
            _ = PosixPtyNative.write(fd, &b, 1);
        }

        private void CloseWakePipe()
        {
            // Close the write end first so a reader blocked in poll() observes
            // POLLHUP instead of polling a recycled descriptor number.
            int writeFd = Interlocked.Exchange(ref _wakePipeWriteFd, -1);
            if (writeFd >= 0)
            {
                PosixPtyNative.close(writeFd);
            }

            int readFd = Interlocked.Exchange(ref _wakePipeReadFd, -1);
            if (readFd >= 0)
            {
                PosixPtyNative.close(readFd);
            }
        }

        private static unsafe void DrainWakePipe(int fd)
        {
            byte b = 0;
            while (PosixPtyNative.read(fd, &b, 1) == 1)
            {
            }
        }

        private static unsafe bool WaitForWritable(int fd, int timeoutMs)
        {
            PosixPtyNative.PollFd p = new() { fd = fd, events = PosixPtyNative.PollOut, revents = 0 };
            return PosixPtyNative.poll(&p, 1, timeoutMs) > 0 &&
                (p.revents & PosixPtyNative.PollOut) != 0;
        }

        private static void SetNonBlocking(int fd)
        {
            int flags = PosixPtyNative.fcntl(fd, PosixPtyNative.FGetFl, 0);
            if (flags >= 0)
            {
                _ = PosixPtyNative.fcntl(fd, PosixPtyNative.FSetFl, flags | PosixPtyNative.ONonblock);
            }
        }

        private static unsafe byte[] ResolveSlavePath(int slaveFd)
        {
            byte[] pathBuffer = new byte[PosixPtyNative.TtyPathBufferSize];
            int rc;
            fixed (byte* pBuf = pathBuffer)
            {
                rc = PosixPtyNative.ttyname_r(slaveFd, pBuf, (nuint)pathBuffer.Length);
            }

            if (rc != 0)
            {
                throw new PtyUnavailableException($"ttyname_r failed (errno: {rc}).");
            }

            int nullIndex = Array.IndexOf(pathBuffer, (byte)0);
            int length = nullIndex >= 0 ? nullIndex + 1 : pathBuffer.Length;
            byte[] result = new byte[length];
            Array.Copy(pathBuffer, result, length);
            result[^1] = 0;
            return result;
        }

        private static string[] BuildEnvironmentEntries()
        {
            var entries = new List<string>();
            bool hasUsableTerm = false;

            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                string? key = entry.Key?.ToString();
                if (string.IsNullOrEmpty(key))
                {
                    continue;
                }

                string value = entry.Value?.ToString() ?? string.Empty;
                if (string.Equals(key, "TERM", StringComparison.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(value) || string.Equals(value, "dumb", StringComparison.OrdinalIgnoreCase))
                    {
                        entries.Add($"TERM={DefaultTerm}");
                    }
                    else
                    {
                        entries.Add($"{key}={value}");
                    }
                    hasUsableTerm = true;
                    continue;
                }

                entries.Add($"{key}={value}");
            }

            if (!hasUsableTerm)
            {
                entries.Add($"TERM={DefaultTerm}");
            }

            return entries.ToArray();
        }

        private static IntPtr AllocZeroed(int size)
        {
            IntPtr ptr = Marshal.AllocHGlobal(size);
            unsafe
            {
                NativeMemory.Clear((void*)ptr, (nuint)size);
            }

            return ptr;
        }

        private static IntPtr[] BuildNullTerminatedUtf8Array(string[] values)
        {
            var array = new IntPtr[values.Length + 1];
            for (int i = 0; i < values.Length; i++)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(values[i]);
                IntPtr mem = Marshal.AllocHGlobal(utf8.Length + 1);
                Marshal.Copy(utf8, 0, mem, utf8.Length);
                Marshal.WriteByte(mem, utf8.Length, 0);
                array[i] = mem;
            }

            array[^1] = IntPtr.Zero;
            return array;
        }

        private static void FreeUtf8Array(IntPtr[]? array)
        {
            if (array is null)
            {
                return;
            }

            for (int i = 0; i < array.Length; i++)
            {
                FreeHGlobalIfNonZero(array[i]);
            }
        }

        private static void FreeHGlobalIfNonZero(IntPtr ptr)
        {
            if (ptr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        private static void SendSignal(int pid, int sig)
        {
            PosixPtyNative.kill(-pid, sig);
            PosixPtyNative.kill(pid, sig);
        }

        private static void CloseFd(ref int fd)
        {
            if (fd >= 0)
            {
                PosixPtyNative.close(fd);
                fd = -1;
            }
        }

        private static bool WaitForTask(Task? task, int timeoutMs)
        {
            if (task is null)
            {
                return true;
            }

            try
            {
                return task.Wait(timeoutMs);
            }
            catch
            {
                return true;
            }
        }

        private static void ThrowIfSpawnError(int errno, string operation)
        {
            if (errno != 0)
            {
                throw new Win32Exception(errno, $"{operation} failed (errno: {errno}).");
            }
        }
    }
}
