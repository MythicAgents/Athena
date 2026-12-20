using System.Text.Json;
using System.Text.Json.Serialization;

namespace cursed.Models
{
    public class DebugEvaluator
    {
        [JsonPropertyName("id")]
        public int id { get; set; }

        [JsonPropertyName("method")]
        public string method { get; set; }

        public DebugEvaluator(string method)
        {
            this.method = method;
        }

        public string toJson()
        {
            return JsonSerializer.Serialize(this, DebugEvaluatorJsonContext.Default.DebugEvaluator);
        }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(DebugEvaluator))]
    public partial class DebugEvaluatorJsonContext : JsonSerializerContext
    {
    }
}
