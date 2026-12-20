using System.Net;
using Agent.Utilities;

namespace upload
{
    public class UploadArgs
    {
        public string path { get; set; } = string.Empty;
        public string filename { get; set; } = string.Empty;
        public string file { get; set; } = string.Empty;
        public string host { get; set; } = string.Empty;
        public int chunk_size { get; set; } = 0;

        public bool Validate(out string message) => Validate(out message, out _);

        public bool Validate(out string message, out string errorCode)
        {
            message = string.Empty;
            errorCode = "invalid_arguments";

            string trimmedHost = this.host.Trim().TrimStart('\\');
            if (!OperatingSystem.IsWindows() &&
                !string.IsNullOrEmpty(trimmedHost) &&
                !trimmedHost.Equals(Dns.GetHostName(), StringComparison.OrdinalIgnoreCase))
            {
                message = $"Remote host uploads are only supported on Windows (host: {trimmedHost}).";
                return false;
            }

            this.path = PathHelper.ExpandPath(this.path);
            if (PathHelper.IsRemoteWindowsHost(this.host))
            {
                if (string.IsNullOrEmpty(this.path) || this.path == ".")
                {
                    message = "Remote upload requires an explicit share path (e.g. C$\\Temp).";
                    return false;
                }

                this.path = PathHelper.ResolveRemoteUncPath(this.path, this.host);
                this.host = trimmedHost;
            }
            else
            {
                this.host = string.IsNullOrEmpty(trimmedHost) ? Dns.GetHostName() : trimmedHost;
                if (string.IsNullOrEmpty(this.path) || this.path == ".")
                {
                    this.path = Directory.GetCurrentDirectory();
                }
                else
                {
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
            }

            if (!Directory.Exists(this.path))
            {
                message = $"Directory doesn't exist: {this.path}";
                errorCode = "not_found";
                return false;
            }

            this.filename = PathHelper.StripEnclosingQuotes(this.filename);
            if (string.IsNullOrEmpty(this.filename))
            {
                message = "No filename specified";
                return false;
            }

            if (!FileTransferHelper.IsValidUploadFilename(this.filename))
            {
                message = $"Invalid filename (must not contain path separators or traversal): {this.filename}";
                return false;
            }

            this.path = PathHelper.CombineDirectoryAndFile(this.path, this.filename);
            errorCode = string.Empty;
            return true;
        }
    }
}
