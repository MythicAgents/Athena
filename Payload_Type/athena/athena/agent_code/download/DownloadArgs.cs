using System.Net;
using Agent.Utilities;

namespace Agent
{
    public class DownloadArgs
    {
        public string path { get; set; } = string.Empty;
        public string file { get; set; } = string.Empty;
        public string host { get; set; } = string.Empty;
        public int chunk_size { get; set; } = 0;

        public bool Validate(out string message) => Validate(out message, out _);

        public bool Validate(out string message, out string errorCode)
        {
            message = string.Empty;
            errorCode = "invalid_arguments";

            this.path = PathHelper.ExpandPath(this.path);
            if (string.IsNullOrEmpty(this.path))
            {
                message = "Missing path parameter";
                return false;
            }

            if (!string.IsNullOrEmpty(this.file))
            {
                this.path = PathHelper.CombineDirectoryAndFile(this.path, this.file);
            }

            string trimmedHost = this.host.Trim().TrimStart('\\');
            if (!OperatingSystem.IsWindows() &&
                !string.IsNullOrEmpty(trimmedHost) &&
                !trimmedHost.Equals(Dns.GetHostName(), StringComparison.OrdinalIgnoreCase))
            {
                message = $"Remote host downloads are only supported on Windows (host: {trimmedHost}).";
                return false;
            }

            if (PathHelper.IsRemoteWindowsHost(this.host))
            {
                this.path = PathHelper.ResolveRemoteUncPath(this.path, this.host);
                this.host = trimmedHost;
            }
            else
            {
                this.host = string.IsNullOrEmpty(trimmedHost) ? Dns.GetHostName() : trimmedHost;
                try
                {
                    this.path = Path.GetFullPath(this.path);
                }
                catch (Exception ex)
                {
                    message = $"Invalid path: {ex.Message}";
                    return false;
                }
            }

            if (!File.Exists(this.path))
            {
                message = $"File doesn't exist: {this.path}";
                errorCode = "not_found";
                return false;
            }

            errorCode = string.Empty;
            return true;
        }
    }
}
