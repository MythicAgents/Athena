using Agent.Utilities;

namespace upload
{
    public class UploadArgs
    {
        public string path { get; set; } = string.Empty;
        public string filename { get; set; } = string.Empty;
        public string file { get; set; } = string.Empty;
        public string host { get; set; } = string.Empty;

        public bool Validate(out string message)
        {
            message = string.Empty;

            this.path = PathHelper.ExpandPath(this.path);
            if (string.IsNullOrEmpty(this.path) || this.path == ".")
            {
                this.path = Directory.GetCurrentDirectory();
            }

            if (PathHelper.IsRemoteWindowsHost(this.host))
            {
                this.path = PathHelper.ResolveRemoteUncPath(this.path, this.host);
            }

            if (!Directory.Exists(this.path))
            {
                message = $"Directory doesn't exist: {this.path}";
                return false;
            }

            this.filename = PathHelper.StripEnclosingQuotes(this.filename);
            if (string.IsNullOrEmpty(this.filename))
            {
                message = "No filename specified";
                return false;
            }

            if (Path.IsPathRooted(this.filename) ||
                this.filename.Contains('/') ||
                this.filename.Contains('\\'))
            {
                message = $"Invalid filename (must not contain path separators): {this.filename}";
                return false;
            }

            this.path = PathHelper.CombineDirectoryAndFile(this.path, this.filename);
            return true;
        }
    }
}
