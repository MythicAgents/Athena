namespace Agent.Profiles
{
    internal sealed class DiscordProfileConfig
    {
        public string Token { get; init; } = string.Empty;
        public ulong ChannelId { get; init; } = 0UL;

        public static DiscordProfileConfig Default { get; } = new()
        {
            Token = "",
            ChannelId = 0UL,
        };
    }
}
