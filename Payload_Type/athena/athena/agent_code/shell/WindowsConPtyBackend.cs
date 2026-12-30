using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Agent.Interfaces;
using Microsoft.Win32.SafeHandles;

namespace Agent.ShellInternal
{
    [SupportedOSPlatform("windows")]
    internal sealed class WindowsConPtyBackend : IShellSessionBackend
    {
        private const int ReadBufferSize = 4096;
        private const int MaxUtf8CarryBytes = 4;
        private const int ReaderDrainTimeoutMs = 2000;
        private const int StopWaitTimeoutMs = 1000;

        private readonly ShellStartOptions _options;
        private readonly ITokenManager? _tokenManager;
        private readonly object _writeLock = new();
        private readonly object _pseudoConsoleLock = new();

        private IntPtr _hPC;
        private IntPtr _hInputWrite;
        private SafeFileHandle? _outputReadHandle;
        private SafeProcessHandle? _processHandle;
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

        public WindowsConPtyBackend(ShellStartOptions options, ITokenManager? tokenManager)
        {
            _options = options;
            _tokenManager = tokenManager;
        }

        public void Start(Action<ReadOnlySpan<byte>> onOutput, Action<int> onExited)
        {
            ArgumentNullException.ThrowIfNull(onOutput);
            ArgumentNullException.ThrowIfNull(onExited);

            if (!WindowsConPtyNative.IsConPtySupported())
            {
                throw new PtyUnavailableException("ConPTY (CreatePseudoConsole) is not available on this Windows version.");
            }

            CreatePipePair(out IntPtr hInputRead, out IntPtr hInputWrite);
            IntPtr hOutputRead = IntPtr.Zero;
            IntPtr hOutputWrite = IntPtr.Zero;
            IntPtr hPC = IntPtr.Zero;

            try
            {
                CreatePipePair(out hOutputRead, out hOutputWrite);

                var size = new WindowsConPtyNative.COORD(_options.Cols, _options.Rows);
                // Revert any task impersonation for the ConPTY creation: running it
                // under the impersonated identity fails with E_ACCESSDENIED.
                int hr = 0;
                IntPtr createdPC = IntPtr.Zero;
                WindowsIdentity.RunImpersonated(SafeAccessTokenHandle.InvalidHandle, () =>
                {
                    hr = WindowsConPtyNative.CreatePseudoConsole(size, hInputRead, hOutputWrite, 0, out createdPC);
                });
                hPC = createdPC;
                if (hr != WindowsConPtyNative.SOk || hPC == IntPtr.Zero)
                {
                    Exception? inner = Marshal.GetExceptionForHR(hr);
                    throw new PtyUnavailableException(
                        $"CreatePseudoConsole failed with HRESULT 0x{hr:X8}.",
                        inner ?? new Win32Exception(hr));
                }

                // Only conhost should hold the child-side pipe ends after CreatePseudoConsole succeeds.
                CloseHandleSafe(ref hInputRead);
                CloseHandleSafe(ref hOutputWrite);

                if (!TrySpawnAttachedProcess(hPC, out WindowsConPtyNative.PROCESS_INFORMATION procInfo, out int lastError))
                {
                    // Close output pipe before ClosePseudoConsole when no reader thread is running to avoid deadlock.
                    CloseHandleSafe(ref hInputWrite);
                    CloseHandleSafe(ref hOutputRead);
                    WindowsConPtyNative.ClosePseudoConsole(hPC);
                    hPC = IntPtr.Zero;
                    throw new Win32Exception(lastError);
                }

                CloseHandleSafe(ref procInfo.hThread);

                _hPC = hPC;
                _hInputWrite = hInputWrite;
                _outputReadHandle = new SafeFileHandle(hOutputRead, ownsHandle: true);
                _processHandle = new SafeProcessHandle(procInfo.hProcess, ownsHandle: true);
                ProcessId = (int)procInfo.dwProcessId;

                hPC = IntPtr.Zero;
                hInputWrite = IntPtr.Zero;
                hOutputRead = IntPtr.Zero;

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
            catch
            {
                CloseHandleSafe(ref hInputRead);
                CloseHandleSafe(ref hOutputWrite);
                CloseHandleSafe(ref hInputWrite);
                CloseHandleSafe(ref hOutputRead);
                if (hPC != IntPtr.Zero)
                {
                    WindowsConPtyNative.ClosePseudoConsole(hPC);
                }
                throw;
            }
        }

        public unsafe void Write(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            lock (_writeLock)
            {
                IntPtr handle = _hInputWrite;
                if (handle == IntPtr.Zero)
                {
                    return;
                }

                fixed (byte* pData = data)
                {
                    uint totalWritten = 0;
                    while (totalWritten < (uint)data.Length)
                    {
                        bool ok = WindowsConPtyNative.WriteFile(
                            handle,
                            pData + totalWritten,
                            (uint)data.Length - totalWritten,
                            out uint written,
                            IntPtr.Zero);
                        if (!ok || written == 0)
                        {
                            break;
                        }

                        totalWritten += written;
                    }
                }
            }
        }

        public void Resize(short cols, short rows)
        {
            if (Volatile.Read(ref _stopping) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            lock (_pseudoConsoleLock)
            {
                if (_hPC == IntPtr.Zero || Volatile.Read(ref _stopping) != 0)
                {
                    return;
                }

                WindowsConPtyNative.ResizePseudoConsole(_hPC, new WindowsConPtyNative.COORD(cols, rows));
            }
        }

        public int Stop()
        {
            if (Interlocked.Exchange(ref _stopped, 1) == 1)
            {
                return Volatile.Read(ref _exitCode);
            }

            Interlocked.Exchange(ref _stopping, 1);
            CloseInputWrite();
            TerminateChildProcess();
            ClosePseudoConsoleOnce();

            if (Volatile.Read(ref _waiterExited) == 0)
            {
                // Skip when the waiter already exited (or when we are ON the waiter
                // task via the onExited -> Dispose chain) to avoid self-waiting.
                WaitForTask(_waiterTask, StopWaitTimeoutMs);
            }

            if (Volatile.Read(ref _readerExited) == 0 &&
                !WaitForTask(_readerTask, StopWaitTimeoutMs))
            {
                CancelOutputRead();
                WaitForTask(_readerTask, StopWaitTimeoutMs);
            }

            CleanupHandles();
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

        private static void CreatePipePair(out IntPtr hRead, out IntPtr hWrite)
        {
            var attrs = new WindowsConPtyNative.SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<WindowsConPtyNative.SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = IntPtr.Zero,
                bInheritHandle = 0,
            };

            if (!WindowsConPtyNative.CreatePipe(out hRead, out hWrite, ref attrs, 0))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }

        private bool TrySpawnAttachedProcess(
            IntPtr hPC,
            out WindowsConPtyNative.PROCESS_INFORMATION procInfo,
            out int lastError)
        {
            procInfo = default;
            lastError = 0;

            nint attrSize = 0;
            WindowsConPtyNative.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
            if (attrSize <= 0)
            {
                lastError = Marshal.GetLastPInvokeError();
                return false;
            }

            IntPtr attrList = Marshal.AllocHGlobal(attrSize);
            bool initialized = false;
            try
            {
                if (!WindowsConPtyNative.InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize))
                {
                    lastError = Marshal.GetLastPInvokeError();
                    return false;
                }
                initialized = true;

                // PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE expects hPC directly as lpValue, not a pointer to hPC.
                if (!WindowsConPtyNative.UpdateProcThreadAttribute(
                    attrList,
                    0,
                    (IntPtr)WindowsConPtyNative.ProcThreadAttributePseudoConsole,
                    hPC,
                    (IntPtr)IntPtr.Size,
                    IntPtr.Zero,
                    IntPtr.Zero))
                {
                    lastError = Marshal.GetLastPInvokeError();
                    return false;
                }

                var startupInfo = new WindowsConPtyNative.STARTUPINFOEXW
                {
                    StartupInfo = new WindowsConPtyNative.STARTUPINFOW
                    {
                        cb = Marshal.SizeOf<WindowsConPtyNative.STARTUPINFOEXW>(),
                        // Force child to bind stdio to the attached ConPTY instead of inheriting redirected parent pipes.
                        dwFlags = WindowsConPtyNative.StartFUseStdHandles,
                    },
                    lpAttributeList = attrList,
                };

                char[] commandLine = (PtyStreamHelpers.FormatWindowsCommandLine(_options.Command) + "\0").ToCharArray();
                uint flags = WindowsConPtyNative.ExtendedStartupInfoPresent | WindowsConPtyNative.CreateUnicodeEnvironment;

                return SpawnWithOptionalToken(commandLine, flags, ref startupInfo, out procInfo, out lastError);
            }
            finally
            {
                if (initialized)
                {
                    WindowsConPtyNative.DeleteProcThreadAttributeList(attrList);
                }

                Marshal.FreeHGlobal(attrList);
            }
        }

        private unsafe bool SpawnWithOptionalToken(
            char[] commandLine,
            uint flags,
            ref WindowsConPtyNative.STARTUPINFOEXW startupInfo,
            out WindowsConPtyNative.PROCESS_INFORMATION procInfo,
            out int lastError)
        {
            procInfo = default;
            lastError = 0;

            using SafeAccessTokenHandle impToken = _options.TokenId > 0 && _tokenManager is not null
                ? _tokenManager.GetImpersonationContext(_options.TokenId)
                : SafeAccessTokenHandle.InvalidHandle;

            fixed (char* pCmd = commandLine)
            {
                if (!impToken.IsInvalid && !impToken.IsClosed)
                {
                    if (!WindowsConPtyNative.DuplicateTokenEx(
                        impToken,
                        WindowsConPtyNative.MaximumAllowedAccess,
                        IntPtr.Zero,
                        WindowsConPtyNative.SecurityImpersonation,
                        WindowsConPtyNative.TokenPrimary,
                        out SafeAccessTokenHandle primaryToken))
                    {
                        lastError = Marshal.GetLastPInvokeError();
                        primaryToken.Dispose();
                        return false;
                    }

                    using (primaryToken)
                    {
                        bool startedAsUser = false;
                        int userError = 0;
                        WindowsConPtyNative.PROCESS_INFORMATION userProcInfo = default;
                        WindowsConPtyNative.STARTUPINFOEXW localStartupInfo = startupInfo;
                        char* localCmd = pCmd;

                        WindowsIdentity.RunImpersonated(SafeAccessTokenHandle.InvalidHandle, () =>
                        {
                            startedAsUser = WindowsConPtyNative.CreateProcessAsUserW(
                                primaryToken,
                                null,
                                localCmd,
                                IntPtr.Zero,
                                IntPtr.Zero,
                                false,
                                flags,
                                IntPtr.Zero,
                                null,
                                ref localStartupInfo,
                                out userProcInfo);
                            if (!startedAsUser)
                            {
                                userError = Marshal.GetLastPInvokeError();
                            }
                        });

                        if (startedAsUser)
                        {
                            procInfo = userProcInfo;
                            return true;
                        }

                        if (userError != WindowsConPtyNative.ErrorPrivilegeNotHeld)
                        {
                            lastError = userError;
                            return false;
                        }
                    }
                }

                char* fallbackCmd = pCmd;
                WindowsConPtyNative.STARTUPINFOEXW fallbackStartupInfo = startupInfo;
                WindowsConPtyNative.PROCESS_INFORMATION fallbackProcInfo = default;
                bool created = false;
                int createError = 0;

                // Revert any task impersonation for the fallback path: CreateProcessW
                // under the impersonated identity fails with E_ACCESSDENIED or
                // ERROR_DIRECTORY.
                WindowsIdentity.RunImpersonated(SafeAccessTokenHandle.InvalidHandle, () =>
                {
                    created = WindowsConPtyNative.CreateProcessW(
                        null,
                        fallbackCmd,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        false,
                        flags,
                        IntPtr.Zero,
                        null,
                        ref fallbackStartupInfo,
                        out fallbackProcInfo);
                    if (!created)
                    {
                        createError = Marshal.GetLastPInvokeError();
                    }
                });

                if (created)
                {
                    procInfo = fallbackProcInfo;
                    return true;
                }

                lastError = createError;
                return false;
            }
        }

        private unsafe void ReadOutputLoop(Action<ReadOnlySpan<byte>> onOutput)
        {
            SafeFileHandle? handle = _outputReadHandle;
            if (handle is null)
            {
                return;
            }

            byte[] buffer = new byte[ReadBufferSize + MaxUtf8CarryBytes];
            int carry = 0;

            try
            {
                while (true)
                {
                    uint bytesRead;
                    bool ok;
                    int error = 0;
                    fixed (byte* pBuf = buffer)
                    {
                        ok = WindowsConPtyNative.ReadFile(
                            handle,
                            pBuf + carry,
                            ReadBufferSize,
                            out bytesRead,
                            IntPtr.Zero);
                        if (!ok)
                        {
                            error = Marshal.GetLastPInvokeError();
                        }
                    }

                    if (!ok || bytesRead == 0)
                    {
                        if (!ok &&
                            error != WindowsConPtyNative.ErrorBrokenPipe &&
                            error != WindowsConPtyNative.ErrorOperationAborted)
                        {
                            break;
                        }
                        break;
                    }

                    int total = carry + (int)bytesRead;
                    (_, carry) = PtyStreamHelpers.FlushUtf8Chunk(buffer, total, onOutput);
                }

                if (carry > 0)
                {
                    onOutput(buffer.AsSpan(0, carry));
                }
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                Volatile.Write(ref _readerExited, 1);
            }
        }

        private void WaitForExitLoop(Action<int> onExited)
        {
            int exitCode = 0;
            SafeProcessHandle? procHandle = _processHandle;
            if (procHandle is not null && !procHandle.IsInvalid && !procHandle.IsClosed)
            {
                try
                {
                    WindowsConPtyNative.WaitForSingleObject(procHandle, WindowsConPtyNative.InfiniteTimeout);
                    if (WindowsConPtyNative.GetExitCodeProcess(procHandle, out uint rawCode))
                    {
                        exitCode = unchecked((int)rawCode);
                    }
                }
                catch (ObjectDisposedException)
                {
                }
            }

            Volatile.Write(ref _exitCode, exitCode);
            Volatile.Write(ref _waiterExited, 1);

            CloseInputWrite();

            // Close ConPTY while the reader loop drains so final output flushes and pre-24H2 Windows does not deadlock.
            ClosePseudoConsoleOnce();

            if (Volatile.Read(ref _readerExited) == 0)
            {
                if (!WaitForTask(_readerTask, ReaderDrainTimeoutMs))
                {
                    CancelOutputRead();
                    WaitForTask(_readerTask, StopWaitTimeoutMs);
                }
            }

            CleanupHandles();
            onExited(exitCode);
        }

        private void TerminateChildProcess()
        {
            // Only terminate while we still own an open, unsignaled process handle:
            // after the waiter reaps the child, CleanupHandles releases the handle and
            // the PID could be reused by an unrelated process.
            SafeProcessHandle? handle = _processHandle;
            if (handle is null || handle.IsInvalid || handle.IsClosed)
            {
                return;
            }

            try
            {
                if (WindowsConPtyNative.WaitForSingleObject(handle, 0) == WindowsConPtyNative.WaitTimeout)
                {
                    WindowsConPtyNative.TerminateProcess(handle, 1);
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void ClosePseudoConsoleOnce()
        {
            IntPtr hPC;
            lock (_pseudoConsoleLock)
            {
                hPC = Interlocked.Exchange(ref _hPC, IntPtr.Zero);
                if (hPC != IntPtr.Zero)
                {
                    WindowsConPtyNative.ClosePseudoConsole(hPC);
                }
            }
        }

        private void CloseInputWrite()
        {
            lock (_writeLock)
            {
                CloseHandleSafe(ref _hInputWrite);
            }
        }

        private void CancelOutputRead()
        {
            SafeFileHandle? handle = _outputReadHandle;
            if (handle is null || handle.IsInvalid || handle.IsClosed)
            {
                return;
            }

            try
            {
                WindowsConPtyNative.CancelIoEx(handle, IntPtr.Zero);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void CleanupHandles()
        {
            CloseInputWrite();
            Interlocked.Exchange(ref _outputReadHandle, null)?.Dispose();
            Interlocked.Exchange(ref _processHandle, null)?.Dispose();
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

        private static void CloseHandleSafe(ref IntPtr handle)
        {
            IntPtr current = Interlocked.Exchange(ref handle, IntPtr.Zero);
            if (current != IntPtr.Zero)
            {
                WindowsConPtyNative.CloseHandle(current);
            }
        }
    }
}
