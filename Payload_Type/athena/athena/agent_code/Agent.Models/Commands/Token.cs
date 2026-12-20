using System.Text.Json.Serialization;

namespace Agent.Models
{
    public class CreateToken
    {
        public string username { get; set; } = string.Empty;
        public string password { get; set; } = string.Empty;
        public string domain { get; set; } = string.Empty;
        public string name { get; set; } = string.Empty;
        public bool netOnly { get; set; }
        public string action { get; set; } = "make";
        public int process_id { get; set; }
    }
    [JsonSerializable(typeof(CreateToken))]
    public partial class CreateTokenJsonContext : JsonSerializerContext
    {
    }
}
