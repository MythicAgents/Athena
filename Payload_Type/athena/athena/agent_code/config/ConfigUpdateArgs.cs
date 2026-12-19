using System.Text.Json.Serialization;

namespace Agent
{
    public class ConfigUpdateArgs
    {
        [JsonPropertyName("sleep")]
        public int sleep { get; set; } = -1;

        [JsonPropertyName("jitter")]
        public int jitter { get; set; } = -1;

        [JsonPropertyName("killdate")]
        public string? killdate { get; set; } = "01/01/0001";

        [JsonPropertyName("chunk_size")]
        public int chunk_size { get; set; } = -1;

        [JsonPropertyName("prettyOutput")]
        public string? prettyOutput { get; set; }

        [JsonPropertyName("pretty_output")]
        public string? pretty_output { get; set; }

        [JsonPropertyName("inject")]
        public int inject { get; set; } = -1;

        [JsonPropertyName("debug")]
        public string? debug { get; set; }
    }
}
