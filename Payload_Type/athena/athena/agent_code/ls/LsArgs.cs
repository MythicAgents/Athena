using Agent.Utilities;

namespace ls
{
    public class LsArgs
    {
        public string path { get; set; } = string.Empty;
        public string file { get; set; } = string.Empty;
        public string host { get; set; } = string.Empty;
        public bool Validate()
        {
            this.path = PathHelper.ExpandPath(this.path);
            if (string.IsNullOrEmpty(this.path))
            {
                this.path = Directory.GetCurrentDirectory();
            }

            if (!string.IsNullOrEmpty(this.file))
            {
                this.path = PathHelper.CombineDirectoryAndFile(this.path, this.file);
            }
            return true;
        }
    }
}
