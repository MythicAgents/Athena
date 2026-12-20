using System.Text.Json.Serialization;

namespace Agent
{
    public class ChromeJsonObject
    {
        [JsonPropertyName("description")]
        public string description { get; set; }

        [JsonPropertyName("devtoolsFrontendUrl")]
        public string devtoolsFrontendUrl { get; set; }

        [JsonPropertyName("id")]
        public string id { get; set; }

        [JsonPropertyName("title")]
        public string title { get; set; }

        [JsonPropertyName("parentId")]
        public string parentId { get; set; }

        [JsonPropertyName("url")]
        public string url { get; set; }

        [JsonPropertyName("webSocketDebuggerUrl")]
        public string webSocketDebuggerUrl { get; set; }
    }
}
