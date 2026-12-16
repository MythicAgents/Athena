namespace Agent.Profiles
{
    internal sealed class HttpProfileConfig
    {
        public string CallbackHost { get; init; } = "http://127.0.0.1";
        public int CallbackPort { get; init; } = 80;
        public string GetUri { get; init; } = "q";
        public string QueryPath { get; init; } = "index";
        public string PostUri { get; init; } = "data";
        public string UserAgent { get; init; } = string.Empty;
        public string HostHeader { get; init; } = string.Empty;
        public string ProxyHost { get; init; } = string.Empty;
        public string ProxyPort { get; init; } = string.Empty;
        public string ProxyUser { get; init; } = string.Empty;
        public string ProxyPass { get; init; } = string.Empty;
        public KeyValuePair<string, string>[] CustomHeaders { get; init; } = [];

        public static HttpProfileConfig Default { get; } = new()
        {
            CallbackHost = "http://10.30.26.115",
            CallbackPort = 80,
            GetUri = "q",
            QueryPath = "index",
            PostUri = "data",
            UserAgent = "",
            HostHeader = "",
            ProxyHost = "",
            ProxyPort = "",
            ProxyUser = "",
            ProxyPass = "",
            CustomHeaders = [],
        };
    }
}
