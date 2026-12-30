using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Agent.ShellInternal
{
    [UnsupportedOSPlatform("windows")]
    internal static partial class PosixPtyNative
    {
        internal const int ORdwr = 0x0002;
        internal const short LinuxSpawnSetSid = 0x0080;
        internal const short MacOsSpawnSetSid = 0x0400;
        internal const nuint LinuxTiocswinsz = 0x5414;
        internal const nuint MacOsTiocswinsz = 0x80087467;
        internal const int Eintr = 4;
        internal const int Eio = 5;
        internal const int Ebadf = 9;
        internal const int SigHup = 1;
        internal const int SigKill = 9;
        internal const int SpawnObjectBufferSize = 1024;
        internal const int TtyPathBufferSize = 256;

        // fcntl(2) commands (identical on Linux and macOS).
        internal const int FGetFd = 1;
        internal const int FSetFd = 2;
        internal const int FGetFl = 3;
        internal const int FSetFl = 4;
        internal const int FdCloexec = 1;

        // O_NONBLOCK differs: 0o4000 (0x800) on Linux, 0x4 on macOS/BSD.
        internal static int ONonblock => OperatingSystem.IsMacOS() ? 0x0004 : 0x0800;
        // EAGAIN differs: 11 on Linux, 35 on macOS.
        internal static int Eagain => OperatingSystem.IsMacOS() ? 35 : 11;

        internal const short PollIn = 0x0001;
        internal const short PollOut = 0x0004;
        internal const short PollErr = 0x0008;
        internal const short PollHup = 0x0010;
        internal const short PollNval = 0x0020;

        /// <summary>
        /// Serializes openpty + FD_CLOEXEC marking (and the follow-up posix_spawnp)
        /// across sessions: without the lock a concurrent posix_spawnp can inherit
        /// another session's freshly opened, not-yet-close-on-exec PTY descriptors.
        /// </summary>
        internal static readonly object FdInheritLock = new();

        private const string LibC = "libc";
        private const string LibUtil = "libutil.so.1";

        [StructLayout(LayoutKind.Sequential)]
        internal struct Winsize
        {
            public ushort ws_row;
            public ushort ws_col;
            public ushort ws_xpixel;
            public ushort ws_ypixel;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PollFd
        {
            public int fd;
            public short events;
            public short revents;
        }

        internal static bool TryOpenPty(short cols, short rows, out int masterFd, out int slaveFd, out int errno)
        {
            masterFd = -1;
            slaveFd = -1;
            errno = 0;

            var winSize = new Winsize
            {
                ws_col = (ushort)cols,
                ws_row = (ushort)rows,
            };

            try
            {
                if (openpty_libc(out masterFd, out slaveFd, IntPtr.Zero, IntPtr.Zero, ref winSize) == 0)
                {
                    return true;
                }

                errno = Marshal.GetLastPInvokeError();
                return false;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                try
                {
                    if (openpty_util(out masterFd, out slaveFd, IntPtr.Zero, IntPtr.Zero, ref winSize) == 0)
                    {
                        return true;
                    }

                    errno = Marshal.GetLastPInvokeError();
                    return false;
                }
                catch (Exception utilEx) when (utilEx is DllNotFoundException or EntryPointNotFoundException)
                {
                    errno = -1;
                    return false;
                }
            }
        }

        /// <summary>
        /// Marks a descriptor close-on-exec (FD_CLOEXEC). Call under <see cref="FdInheritLock"/>
        /// so concurrent posix_spawnp calls cannot inherit the descriptor first.
        /// </summary>
        internal static void SetCloexec(int fd)
        {
            _ = fcntl(fd, FSetFd, FdCloexec);
        }

        [LibraryImport(LibC, EntryPoint = "openpty", SetLastError = true)]
        private static partial int openpty_libc(
            out int amaster,
            out int aslave,
            IntPtr name,
            IntPtr termp,
            ref Winsize winp);

        [LibraryImport(LibUtil, EntryPoint = "openpty", SetLastError = true)]
        private static partial int openpty_util(
            out int amaster,
            out int aslave,
            IntPtr name,
            IntPtr termp,
            ref Winsize winp);

        [LibraryImport(LibC, SetLastError = true)]
        internal static unsafe partial int ttyname_r(int fd, byte* buf, nuint buflen);

        [LibraryImport(LibC)]
        internal static partial int posix_spawn_file_actions_init(IntPtr fileActions);

        [LibraryImport(LibC)]
        internal static partial int posix_spawn_file_actions_destroy(IntPtr fileActions);

        [LibraryImport(LibC)]
        internal static partial int posix_spawn_file_actions_addclose(IntPtr fileActions, int fd);

        [LibraryImport(LibC)]
        internal static unsafe partial int posix_spawn_file_actions_addopen(
            IntPtr fileActions,
            int fd,
            byte* path,
            int oflag,
            uint mode);

        [LibraryImport(LibC)]
        internal static partial int posix_spawn_file_actions_adddup2(IntPtr fileActions, int fd, int newFd);

        [LibraryImport(LibC)]
        internal static partial int posix_spawnattr_init(IntPtr attr);

        [LibraryImport(LibC)]
        internal static partial int posix_spawnattr_destroy(IntPtr attr);

        [LibraryImport(LibC)]
        internal static partial int posix_spawnattr_setflags(IntPtr attr, short flags);

        [LibraryImport(LibC)]
        internal static unsafe partial int posix_spawnp(
            out int pid,
            byte* file,
            IntPtr fileActions,
            IntPtr attrp,
            IntPtr* argv,
            IntPtr* envp);

        [LibraryImport(LibC, SetLastError = true)]
        internal static unsafe partial nint read(int fd, byte* buf, nuint count);

        [LibraryImport(LibC, SetLastError = true)]
        internal static unsafe partial nint write(int fd, byte* buf, nuint count);

        [LibraryImport(LibC, SetLastError = true)]
        internal static partial int close(int fd);

        [LibraryImport(LibC, SetLastError = true)]
        internal static partial int waitpid(int pid, out int status, int options);

        [LibraryImport(LibC, SetLastError = true)]
        internal static partial int kill(int pid, int sig);

        [LibraryImport(LibC, SetLastError = true)]
        internal static partial int fcntl(int fd, int cmd, int arg);

        [LibraryImport(LibC, SetLastError = true)]
        internal static unsafe partial int pipe(int* fds);

        [LibraryImport(LibC, SetLastError = true)]
        internal static unsafe partial int poll(PollFd* fds, nuint nfds, int timeoutMs);

        [LibraryImport(LibC, SetLastError = true)]
        internal static partial int tcgetpgrp(int fd);

        [SupportedOSPlatform("linux")]
        [LibraryImport(LibC, SetLastError = true)]
        internal static partial int ioctl(int fd, nuint request, ref Winsize winp);
    }
}
