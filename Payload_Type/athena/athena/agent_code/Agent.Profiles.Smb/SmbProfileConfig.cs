namespace Agent.Profiles
{
    internal sealed class SmbProfileConfig
    {
        public string PipeName { get; init; } = "pipe_name";

        public static SmbProfileConfig Default { get; } = new()
        {
            PipeName = "pipe_name",
        };
    }
}
