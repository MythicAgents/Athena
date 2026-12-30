namespace Agent.Profiles
{
    internal sealed class DnsProfileConfig
    {
        public string[] Domains { get; init; } = [];
        public string DnsServer { get; init; } = "8.8.8.8:53";
        public string RecordType { get; init; } = "A";
        public string DomainRotation { get; init; } = "fail-over";
        public int FailoverThreshold { get; init; } = 5;
        public int MaxQueryLength { get; init; } = 254;
        public int MaxSubdomainLength { get; init; } = 63;

        public static DnsProfileConfig Default { get; } = new()
        {
            Domains = [],
            DnsServer = "8.8.8.8:53",
            RecordType = "A",
            DomainRotation = "fail-over",
            FailoverThreshold = 5,
            MaxQueryLength = 254,
            MaxSubdomainLength = 63,
        };
    }
}
