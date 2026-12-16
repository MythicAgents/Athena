namespace Agent.Profiles.Websocket
{
    internal sealed class WebsocketProfileConfig
    {
        public string CallbackHost { get; init; } = "ws://127.0.0.1";
        public int CallbackPort { get; init; } = 8081;
        public string Endpoint { get; init; } = "socket";
        public string UserAgent { get; init; } = string.Empty;
        public string HostHeader { get; init; } = string.Empty;

        public static WebsocketProfileConfig Default { get; } = new()
        {
            CallbackHost = "ws://127.0.0.1",
            CallbackPort = 8081,
            Endpoint = "socket",
            UserAgent = "",
            HostHeader = "",
        };
    }
}
