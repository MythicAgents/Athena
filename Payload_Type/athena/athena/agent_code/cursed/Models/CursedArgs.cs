using System.Text.Json.Serialization;

namespace Agent
{
    public class CursedArgs
    {
        [JsonPropertyName("debug_port")]
        public int debug_port { get; set; } = 0;

        [JsonPropertyName("payload")]
        public string payload { get; set; }

        [JsonPropertyName("parent")]
        public int parent { get; set; } = 0;

        [JsonPropertyName("target")]
        public string target { get; set; }
    }
}
