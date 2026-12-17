using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Agent.Models
{
    [Serializable]
    public class SmbMessage
    {
        [JsonPropertyName("guid")]
        public string guid { get; set; }

        [JsonPropertyName("message_type")]
        public string message_type { get; set; }

        [JsonPropertyName("delegate_message")]
        public string delegate_message { get; set; }

        [JsonPropertyName("agent_guid")]
        public string agent_guid { get; set; }

        [JsonPropertyName("final")]
        public bool final { get; set; }
    }
}
