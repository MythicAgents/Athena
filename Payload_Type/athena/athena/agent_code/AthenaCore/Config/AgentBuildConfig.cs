namespace Agent.Config
{
    internal sealed class AgentBuildConfig
    {
        public string Uuid { get; init; } = string.Empty;
        public string Psk { get; init; } = string.Empty;
        public int Sleep { get; init; } = 60;
        public int Jitter { get; init; } = 10;
        public string KillDate { get; init; } = string.Empty;

        public static AgentBuildConfig Default { get; } = new()
        {
            Uuid = "",
            Psk = "",
            Sleep = 60,
            Jitter = 10,
            KillDate = "",
        };
    }
}
