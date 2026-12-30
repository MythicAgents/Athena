namespace Agent
{
    public sealed class TcpLinkArgs
    {
        public string action { get; set; } = string.Empty;
        public string hostname { get; set; } = string.Empty;
        public string address { get; set; } = string.Empty;
        public int port { get; set; }
        public string link_id { get; set; } = string.Empty;

        public string EffectiveHost =>
            !string.IsNullOrWhiteSpace(hostname) ? hostname.Trim() : address?.Trim() ?? string.Empty;
    }
}
