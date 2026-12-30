namespace Agent.Profiles
{
    internal sealed class TcpProfileConfig
    {
        public int Port { get; init; } = 40000;
        public bool LocalhostOnly { get; init; } = false;

        public static TcpProfileConfig Default { get; } = new()
        {
            Port = 40000,
            LocalhostOnly = false,
        };
    }
}
