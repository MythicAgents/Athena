namespace Agent.Profiles
{
    internal sealed class HttpxProfileConfig
    {
        public string[] CallbackDomains { get; init; } = [];
        public string DomainRotation { get; init; } = "fail-over";
        public int FailoverThreshold { get; init; } = 5;
        public string ProxyHost { get; init; } = string.Empty;
        public string ProxyPort { get; init; } = string.Empty;
        public string ProxyUser { get; init; } = string.Empty;
        public string ProxyPass { get; init; } = string.Empty;
        public HttpxVariationConfig GetVariation { get; init; } = new();
        public HttpxVariationConfig PostVariation { get; init; } = new();

        public static HttpxProfileConfig Default { get; } = new()
        {
            CallbackDomains = [],
            DomainRotation = "fail-over",
            FailoverThreshold = 5,
            ProxyHost = "",
            ProxyPort = "",
            ProxyUser = "",
            ProxyPass = "",
            GetVariation = new HttpxVariationConfig(),
            PostVariation = new HttpxVariationConfig(),
        };
    }
}
