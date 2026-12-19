using Agent.Utilities;

namespace rm
{
    public class RmArgs
    {
        public string path { get; set; } = string.Empty;
        public string file { get; set; } = string.Empty;
        public string host { get; set; } = string.Empty;

        public bool Validate(out string message)
        {
            message = string.Empty;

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

            if (PathHelper.IsRemoteWindowsHost(this.host))
            {
                this.path = PathHelper.ResolveRemoteUncPath(this.path, this.host);
            }

            if (!File.Exists(this.path) && !Directory.Exists(this.path))
            {
                message = $"Path doesn't exist: {this.path}";
                return false;
            }

            return true;
        }
    }
}
