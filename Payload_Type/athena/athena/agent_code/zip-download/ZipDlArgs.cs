using Agent.Utilities;

namespace Agent
{
    public class ZipDlArgs
    {
        public string source { get; set; } = string.Empty;
        public string destination { get; set; } = string.Empty;
        public bool write { get; set; } = false; // Write to disk first before downloading, otherwise hold in memory.
        public bool force { get; set; } = false;
        public bool cleanup { get; set; } = false; // When write=true, delete staged archive after download completes or fails.
        public int chunk_size { get; set; } = 0;

        public bool Validate()
        {
            this.source = PathHelper.ExpandPath(this.source);
            if (string.IsNullOrEmpty(this.source))
            {
                return false;
            }

            this.source = Path.GetFullPath(this.source);
            this.destination = PathHelper.ExpandPath(this.destination);

            if (this.write)
            {
                if (string.IsNullOrEmpty(this.destination))
                {
                    return false;
                }

                this.destination = Path.GetFullPath(this.destination);
            }

            return true;
        }
    }
}
