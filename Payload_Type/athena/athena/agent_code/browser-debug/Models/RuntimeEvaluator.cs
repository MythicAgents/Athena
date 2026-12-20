using System.Text.Json;
using System.Text.Json.Serialization;

namespace cursed.Models
{
    public class RuntimeEvaluator
    {
        [JsonPropertyName("id")]
        public int id { get; set; }

        [JsonPropertyName("method")]
        public string method { get; set; }

        [JsonPropertyName("params")]
        public RuntimeEvaluatorParams @params { get; set; }

        public RuntimeEvaluator(string jscode)
        {
            this.@params = new RuntimeEvaluatorParams(jscode);
            this.id = 1;
            this.method = "Runtime.evaluate";
        }

        public string toJson()
        {
            return JsonSerializer.Serialize(this, RuntimeEvaluatorJsonContext.Default.RuntimeEvaluator);
        }
    }

    public class RuntimeEvaluatorParams
    {
        [JsonPropertyName("expression")]
        public string expression { get; set; }

        [JsonPropertyName("returnByValue")]
        public bool returnByValue { get; set; }

        public RuntimeEvaluatorParams(string expression)
        {
            this.expression = expression;
            this.returnByValue = true;
        }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(RuntimeEvaluator))]
    [JsonSerializable(typeof(RuntimeEvaluatorParams))]
    public partial class RuntimeEvaluatorJsonContext : JsonSerializerContext
    {
    }
}
