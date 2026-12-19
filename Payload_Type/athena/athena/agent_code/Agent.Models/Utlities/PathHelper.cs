using System.Net;

namespace Agent.Utilities
{
    public static class PathHelper
    {
        /// <summary>
        /// Strips a single matching pair of enclosing double or single quotes without
        /// removing quote characters embedded inside valid POSIX filenames.
        /// </summary>
        public static string StripEnclosingQuotes(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            string trimmed = raw.Trim();
            if (trimmed.Length >= 2 &&
                ((trimmed[0] == '"' && trimmed[^1] == '"') ||
                 (trimmed[0] == '\'' && trimmed[^1] == '\'')))
            {
                return trimmed[1..^1].Trim();
            }

            return trimmed;
        }

        /// <summary>
        /// Strips enclosing quotes and expands a leading <c>~</c> to the current user's
        /// profile directory across Windows, Linux, and macOS.
        /// </summary>
        public static string ExpandPath(string? raw)
        {
            string cleaned = StripEnclosingQuotes(raw);
            if (string.IsNullOrEmpty(cleaned) || cleaned[0] != '~')
            {
                return cleaned;
            }

            if (cleaned.Length == 1)
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return string.IsNullOrEmpty(home) ? cleaned : home;
            }

            if (cleaned[1] == '/' || cleaned[1] == '\\')
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrEmpty(home))
                {
                    return cleaned;
                }

                string rest = cleaned[2..];
                return string.IsNullOrEmpty(rest) ? home : Path.Combine(home, rest);
            }

            return cleaned;
        }

        /// <summary>
        /// Returns true only on Windows when <paramref name="host"/> refers to a remote host.
        /// </summary>
        public static bool IsRemoteWindowsHost(string? host)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(host))
            {
                return false;
            }

            string cleanHost = host.Trim().TrimStart('\\');
            if (string.IsNullOrEmpty(cleanHost))
            {
                return false;
            }

            return !cleanHost.Equals(Dns.GetHostName(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Combines a Windows remote host and path into a UNC path safely, without
        /// double-prefixing already-UNC paths or dropping the host on leading slashes.
        /// On Linux/macOS, returns <paramref name="path"/> unchanged.
        /// </summary>
        public static string ResolveRemoteUncPath(string path, string? host)
        {
            if (!IsRemoteWindowsHost(host))
            {
                return path;
            }

            if (path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return path;
            }

            string cleanHost = host!.Trim().TrimStart('\\');
            string relativePart = path.TrimStart('\\', '/');
            return string.IsNullOrEmpty(relativePart)
                ? @"\\" + cleanHost
                : Path.Join(@"\\" + cleanHost, relativePart);
        }
    }
}
