using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agent.Models
{
    public class ProcessTaskResponse : TaskResponse
    {
        public List<ServerProcessInfo> processes { get; set; } = new();
        public override string ToJson()
        {
            return JsonSerializer.Serialize(this, ProcessResponseJsonContext.Default.ProcessTaskResponse);
        }
    }
    [JsonSerializable(typeof(ProcessTaskResponse))]
    [JsonSerializable(typeof(string))]
    [JsonSerializable(typeof(int))]
    [JsonSerializable(typeof(bool))]
    [JsonSerializable(typeof(long))]
    public partial class ProcessResponseJsonContext : JsonSerializerContext
    {
    }

    public class ServerProcessInfo
    {
        public int process_id { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? architecture { get; set; }

        public string name { get; set; } = string.Empty;

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? user { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? bin_path { get; set; }

        public int parent_process_id { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? command_line { get; set; }

        public long start_time { get; set; }

        public string description { get; set; } = string.Empty;

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? signer { get; set; }

        public bool update_deleted { get; set; } = true;
    }
}
