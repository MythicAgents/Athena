namespace Agent.Profiles
{
    internal sealed class ZoomProfileConfig
    {
        public string AccountId { get; init; } = string.Empty;
        public string ClientId { get; init; } = string.Empty;
        public string ClientSecret { get; init; } = string.Empty;
        public string UserId { get; init; } = string.Empty;
        public string ChannelId { get; init; } = string.Empty;
        public string ApiBase { get; init; } = "https://api.zoom.us/v2";
        public string OAuthBase { get; init; } = "https://zoom.us/oauth";

        public static ZoomProfileConfig Default { get; } = new()
        {
            AccountId = "",
            ClientId = "",
            ClientSecret = "",
            UserId = "",
            ChannelId = "",
            ApiBase = "https://api.zoom.us/v2",
            OAuthBase = "https://zoom.us/oauth",
        };
    }
}
