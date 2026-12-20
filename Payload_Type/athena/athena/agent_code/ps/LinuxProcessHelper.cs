using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Agent.Models;

namespace Agent
{
    internal static partial class LinuxProcessHelper
    {
        private const string ProcRoot = "/proc";
        private const string ProcStatPath = "/proc/stat";
        private const string EtcPasswdPath = "/etc/passwd";
        private const int ScClkTck = 2;
        private const long DefaultClockTicksPerSecond = 100;
        private const int StatPpidFieldIndex = 1;
        private const int StatStartTimeFieldIndex = 19;
        private const int PasswdMinColumns = 3;
        private const int PasswdUserColumn = 0;
        private const int PasswdUidColumn = 2;

        [LibraryImport("libc", EntryPoint = "sysconf", SetLastError = true)]
        private static partial nint Sysconf(int name);

        [SupportedOSPlatform("linux")]
        public static bool TryGetProcesses(out List<ServerProcessInfo> processes, out string error)
        {
            processes = new List<ServerProcessInfo>();
            error = string.Empty;

            if (!Directory.Exists(ProcRoot))
            {
                error = $"Process filesystem '{ProcRoot}' is not available.";
                return false;
            }

            long bootTimeSeconds = TryReadBootTimeSeconds(ProcStatPath);
            long ticksPerSecond = GetClockTicksPerSecond();
            Dictionary<uint, string> uidMap = LoadPasswdUsers(EtcPasswdPath);

            try
            {
                foreach (string entry in Directory.EnumerateDirectories(ProcRoot))
                {
                    string dirName = Path.GetFileName(entry);
                    if (!int.TryParse(dirName, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0)
                    {
                        continue;
                    }

                    ServerProcessInfo? info = TryReadProcessInfo(entry, pid, bootTimeSeconds, ticksPerSecond, uidMap);
                    if (info is not null)
                    {
                        processes.Add(info);
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                error = $"Failed to enumerate Linux processes: {ex.Message}";
                return false;
            }
        }

        private static ServerProcessInfo? TryReadProcessInfo(
            string procDir,
            int pid,
            long bootTimeSeconds,
            long ticksPerSecond,
            Dictionary<uint, string> uidMap)
        {
            string? statContent = TryReadText(Path.Combine(procDir, "stat"));
            if (statContent is null || !TryParseProcStat(statContent, out string comm, out int ppid, out ulong startTicks))
            {
                return null;
            }

            string? statusContent = TryReadText(Path.Combine(procDir, "status"));
            string? user = ResolveUserFromStatus(statusContent, uidMap);
            string? cmdline = TryReadCommandLine(Path.Combine(procDir, "cmdline"));
            string? binPath = TryResolveExePath(Path.Combine(procDir, "exe"));

            return new ServerProcessInfo
            {
                process_id = pid,
                parent_process_id = ppid,
                name = comm,
                user = user,
                bin_path = binPath,
                command_line = cmdline,
                start_time = ComputeStartTimeMs(bootTimeSeconds, startTicks, ticksPerSecond),
                description = string.Empty,
            };
        }

        internal static long ParseBootTimeSeconds(string procStatContent)
        {
            using var reader = new StringReader(procStatContent);
            while (reader.ReadLine() is string line)
            {
                if (!line.StartsWith("btime ", StringComparison.Ordinal))
                {
                    continue;
                }

                string value = line.AsSpan("btime ".Length).Trim().ToString();
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long btime))
                {
                    return btime;
                }
            }

            return 0;
        }

        internal static Dictionary<uint, string> ParsePasswd(string passwdContent)
        {
            var users = new Dictionary<uint, string>();
            using var reader = new StringReader(passwdContent);
            while (reader.ReadLine() is string line)
            {
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                {
                    continue;
                }

                string[] parts = line.Split(':');
                if (parts.Length < PasswdMinColumns || string.IsNullOrEmpty(parts[PasswdUserColumn]))
                {
                    continue;
                }

                if (uint.TryParse(parts[PasswdUidColumn], NumberStyles.None, CultureInfo.InvariantCulture, out uint uid))
                {
                    users.TryAdd(uid, parts[PasswdUserColumn]);
                }
            }

            return users;
        }

        internal static bool TryParseProcStat(string statContent, out string comm, out int ppid, out ulong startTicks)
        {
            comm = string.Empty;
            ppid = 0;
            startTicks = 0;

            int firstOpen = statContent.IndexOf('(');
            int lastClose = statContent.LastIndexOf(')');
            if (firstOpen < 0 || lastClose <= firstOpen)
            {
                return false;
            }

            comm = statContent.Substring(firstOpen + 1, lastClose - firstOpen - 1);
            string[] fields = statContent.Substring(lastClose + 1)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

            if (fields.Length <= StatStartTimeFieldIndex)
            {
                return false;
            }

            if (!int.TryParse(fields[StatPpidFieldIndex], NumberStyles.Integer, CultureInfo.InvariantCulture, out ppid))
            {
                return false;
            }

            _ = ulong.TryParse(fields[StatStartTimeFieldIndex], NumberStyles.None, CultureInfo.InvariantCulture, out startTicks);
            return true;
        }

        internal static bool TryParseProcStatusUid(string statusContent, out uint uid)
        {
            uid = 0;
            using var reader = new StringReader(statusContent);
            while (reader.ReadLine() is string line)
            {
                if (!line.StartsWith("Uid:", StringComparison.Ordinal))
                {
                    continue;
                }

                string[] tokens = line.Substring("Uid:".Length)
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length == 0)
                {
                    return false;
                }

                string preferred = tokens.Length >= 2 ? tokens[1] : tokens[0];
                return uint.TryParse(preferred, NumberStyles.None, CultureInfo.InvariantCulture, out uid);
            }

            return false;
        }

        internal static string? FormatCmdline(ReadOnlySpan<byte> rawBytes)
        {
            while (rawBytes.Length > 0 && rawBytes[^1] == 0)
            {
                rawBytes = rawBytes[..^1];
            }

            if (rawBytes.IsEmpty)
            {
                return null;
            }

            string decoded = Encoding.UTF8.GetString(rawBytes).Replace('\0', ' ');
            return decoded.Length > 0 ? decoded : null;
        }

        internal static long ComputeStartTimeMs(long bootTimeSeconds, ulong startTicks, long ticksPerSecond)
        {
            if (bootTimeSeconds <= 0 || ticksPerSecond <= 0)
            {
                return 0;
            }

            return (bootTimeSeconds * 1000L) + (long)((startTicks * 1000UL) / (ulong)ticksPerSecond);
        }

        private static string? ResolveUserFromStatus(string? statusContent, Dictionary<uint, string> uidMap)
        {
            if (statusContent is null || !TryParseProcStatusUid(statusContent, out uint uid))
            {
                return null;
            }

            return uidMap.TryGetValue(uid, out string? username)
                ? username
                : uid.ToString(CultureInfo.InvariantCulture);
        }

        private static long TryReadBootTimeSeconds(string path)
        {
            string? content = TryReadText(path);
            return content is null ? 0 : ParseBootTimeSeconds(content);
        }

        private static Dictionary<uint, string> LoadPasswdUsers(string path)
        {
            string? content = TryReadText(path);
            return content is null ? new Dictionary<uint, string>() : ParsePasswd(content);
        }

        private static long GetClockTicksPerSecond()
        {
            try
            {
                long value = Sysconf(ScClkTck);
                return value > 0 ? value : DefaultClockTicksPerSecond;
            }
            catch
            {
                return DefaultClockTicksPerSecond;
            }
        }

        private static string? TryReadText(string path)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch
            {
                return null;
            }
        }

        private static string? TryReadCommandLine(string path)
        {
            try
            {
                return FormatCmdline(File.ReadAllBytes(path));
            }
            catch
            {
                return null;
            }
        }

        private static string? TryResolveExePath(string path)
        {
            try
            {
                FileSystemInfo? target = File.ResolveLinkTarget(path, returnFinalTarget: true);
                return target?.FullName;
            }
            catch
            {
                return null;
            }
        }
    }
}
