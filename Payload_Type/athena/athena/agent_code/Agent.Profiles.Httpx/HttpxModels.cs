namespace Agent.Profiles
{
    internal readonly record struct HttpxTransformStep(string Action, string Value);

    internal sealed class HttpxDomainHeaders
    {
        public string Domain { get; init; } = string.Empty;
        public KeyValuePair<string, string>[] Headers { get; init; } = [];
    }

    internal sealed class HttpxVariationConfig
    {
        public string Verb { get; init; } = "GET";
        public string[] Uris { get; init; } = [];
        public KeyValuePair<string, string>[] ClientHeaders { get; init; } = [];
        public KeyValuePair<string, string>[] ClientParameters { get; init; } = [];
        public HttpxDomainHeaders[] DomainSpecificHeaders { get; init; } = [];
        public string MessageLocation { get; init; } = string.Empty;
        public string MessageName { get; init; } = string.Empty;
        public HttpxTransformStep[] ClientTransforms { get; init; } = [];
        public KeyValuePair<string, string>[] ServerHeaders { get; init; } = [];
        public HttpxTransformStep[] ServerTransforms { get; init; } = [];

        public bool IsConfigured => Uris.Length > 0;
    }
}
