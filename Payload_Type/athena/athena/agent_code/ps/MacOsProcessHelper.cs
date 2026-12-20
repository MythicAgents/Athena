using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Agent.Models;

namespace Agent
{
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct ProcBsdInfo
    {
        public uint pbi_flags;
        public uint pbi_status;
        public uint pbi_xstatus;
        public uint pbi_pid;
        public uint pbi_ppid;
        public uint pbi_uid;
        public uint pbi_gid;
        public uint pbi_ruid;
        public uint pbi_rgid;
        public uint pbi_svuid;
        public uint pbi_svgid;
        public uint rfu_1;
        public fixed byte pbi_comm[MacOsProcessHelper.MaxCommLen];
        public fixed byte pbi_name[MacOsProcessHelper.MaxNameLen];
        public uint pbi_nfiles;
        public uint pbi_pgid;
        public uint pbi_pjobc;
        public uint e_tdev;
        public uint e_tpgid;
        public int pbi_nice;
        public ulong pbi_start_tvsec;
        public ulong pbi_start_tvusec;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DarwinPasswd
    {
        public IntPtr pw_name;
        public IntPtr pw_passwd;
        public uint pw_uid;
        public uint pw_gid;
        public long pw_change;
        public IntPtr pw_class;
        public IntPtr pw_gecos;
        public IntPtr pw_dir;
        public IntPtr pw_shell;
        public long pw_expire;
    }

    internal static partial class MacOsProcessHelper
    {
        internal const int MaxCommLen = 16;
        internal const int MaxNameLen = 32;
        private const int ProcPidTBsdInfo = 3;
        private const uint ProcPidPathInfoMaxSize = 4096;
        private const int PidBufferPadding = 64;
        private const int PasswdBufferSize = 4096;
        private const uint ProcFlagLp64 = 0x00000002;
        private const uint ProcFlagTranslated = 0x00020000;

        [LibraryImport("libproc", SetLastError = true)]
        private static unsafe partial int proc_listallpids(int* buffer, int buffersize);

        [LibraryImport("libproc", SetLastError = true)]
        private static unsafe partial int proc_pidinfo(
            int pid,
            int flavor,
            ulong arg,
            void* buffer,
            int buffersize);

        [LibraryImport("libproc", SetLastError = true)]
        private static unsafe partial int proc_pidpath(
            int pid,
            byte* buffer,
            uint buffersize);

        [LibraryImport("libSystem.B.dylib")]
        private static unsafe partial int getpwuid_r(
            uint uid,
            DarwinPasswd* pwd,
            byte* buf,
            nuint buflen,
            DarwinPasswd** result);

        [SupportedOSPlatform("macos")]
        public static unsafe bool TryGetProcesses(out List<ServerProcessInfo> processes, out string error)
        {
            processes = new List<ServerProcessInfo>();
            error = string.Empty;

            int estimatedCount = proc_listallpids(null, 0);
            if (estimatedCount <= 0)
            {
                error = $"Failed to query macOS process count (errno {Marshal.GetLastPInvokeError()}).";
                return false;
            }

            int[] pids = new int[Math.Max(estimatedCount * 2, estimatedCount + PidBufferPadding)];
            int actualCount;
            fixed (int* pidsPtr = pids)
            {
                actualCount = proc_listallpids(pidsPtr, pids.Length * sizeof(int));
            }

            if (actualCount < 0)
            {
                error = $"Failed to list macOS processes (errno {Marshal.GetLastPInvokeError()}).";
                return false;
            }

            actualCount = Math.Min(actualCount, pids.Length);
            var uidCache = new Dictionary<uint, string>();
            var seenPids = new HashSet<int>(actualCount);

            for (int i = 0; i < actualCount; i++)
            {
                int pid = pids[i];
                if (pid < 0 || !seenPids.Add(pid))
                {
                    continue;
                }

                ServerProcessInfo? info = TryBuildProcessInfo(pid, uidCache);
                if (info is not null)
                {
                    processes.Add(info);
                }
            }

            return true;
        }

        private static unsafe ServerProcessInfo? TryBuildProcessInfo(int pid, Dictionary<uint, string> uidCache)
        {
            ProcBsdInfo bsdInfo = default;
            int expectedSize = Marshal.SizeOf<ProcBsdInfo>();
            int bytesRead = proc_pidinfo(pid, ProcPidTBsdInfo, 0, &bsdInfo, expectedSize);
            if (bytesRead < expectedSize)
            {
                return null;
            }

            string? binPath = TryGetPidPath(pid);
            string name = ReadUtf8Fixed(bsdInfo.pbi_name, MaxNameLen);
            if (string.IsNullOrEmpty(name))
            {
                name = ReadUtf8Fixed(bsdInfo.pbi_comm, MaxCommLen);
            }
            if (string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(binPath))
            {
                name = Path.GetFileName(binPath);
            }

            return new ServerProcessInfo
            {
                process_id = pid,
                parent_process_id = (int)bsdInfo.pbi_ppid,
                name = name,
                user = ResolveUser(bsdInfo.pbi_uid, uidCache),
                bin_path = binPath,
                architecture = MapProcessArchitecture(bsdInfo.pbi_flags, RuntimeInformation.OSArchitecture),
                start_time = ComputeStartTimeMs(bsdInfo.pbi_start_tvsec, bsdInfo.pbi_start_tvusec),
                description = string.Empty,
            };
        }

        private static unsafe string? TryGetPidPath(int pid)
        {
            byte* pathBuf = stackalloc byte[(int)ProcPidPathInfoMaxSize];
            int length = proc_pidpath(pid, pathBuf, ProcPidPathInfoMaxSize);
            if (length <= 0)
            {
                return null;
            }

            int clampedLength = Math.Min(length, (int)ProcPidPathInfoMaxSize);
            return Encoding.UTF8.GetString(new ReadOnlySpan<byte>(pathBuf, clampedLength));
        }

        private static unsafe string ResolveUser(uint uid, Dictionary<uint, string> uidCache)
        {
            if (uidCache.TryGetValue(uid, out string? cached))
            {
                return cached;
            }

            string resolved = TryLookupUsername(uid) ?? uid.ToString(CultureInfo.InvariantCulture);
            uidCache[uid] = resolved;
            return resolved;
        }

        private static unsafe string? TryLookupUsername(uint uid)
        {
            DarwinPasswd pwd = default;
            DarwinPasswd* result = null;
            byte[] buffer = new byte[PasswdBufferSize];

            fixed (byte* bufPtr = buffer)
            {
                int rc = getpwuid_r(uid, &pwd, bufPtr, (nuint)buffer.Length, &result);
                if (rc != 0 || result == null || pwd.pw_name == IntPtr.Zero)
                {
                    return null;
                }

                return Marshal.PtrToStringUTF8(pwd.pw_name);
            }
        }

        internal static unsafe string ReadUtf8Fixed(byte* ptr, int maxLength)
        {
            ReadOnlySpan<byte> span = new(ptr, maxLength);
            int nullIndex = span.IndexOf((byte)0);
            ReadOnlySpan<byte> slice = nullIndex >= 0 ? span[..nullIndex] : span;
            return slice.IsEmpty ? string.Empty : Encoding.UTF8.GetString(slice);
        }

        internal static long ComputeStartTimeMs(ulong startTvSec, ulong startTvUsec) =>
            startTvSec == 0 && startTvUsec == 0
                ? 0
                : (long)((startTvSec * 1000UL) + (startTvUsec / 1000UL));

        internal static string MapProcessArchitecture(uint pbiFlags, Architecture osArchitecture)
        {
            if (osArchitecture == Architecture.Arm64)
            {
                return (pbiFlags & ProcFlagTranslated) != 0 ? "x64" : "arm64";
            }

            return (pbiFlags & ProcFlagLp64) != 0 ? "x64" : "x86";
        }
    }
}
