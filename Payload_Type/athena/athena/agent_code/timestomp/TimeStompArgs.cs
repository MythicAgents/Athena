using Agent.Utilities;

namespace Agent
{
    public class TimeStompArgs
    {
        public string source { get; set; } = string.Empty;
        public string destination { get; set; } = string.Empty;

        public bool Validate(out string message)
        {
            message = String.Empty;
            this.source = PathHelper.ExpandPath(this.source);
            this.destination = PathHelper.ExpandPath(this.destination);

            if (string.IsNullOrEmpty(this.source))
            {
                message = "Missing source file!";
                return false;
            }

            if (string.IsNullOrEmpty(this.destination))
            {
                message = "Missing destination file!";
                return false;
            }

            if (!File.Exists(this.source))
            {
                message = "Source file doesn't exist!";
                return false;
            }

            if (!File.Exists(this.destination))
            {
                message = "Destination file doesn't exist!";
                return false;
            }

            return true;

        }
    }
}
