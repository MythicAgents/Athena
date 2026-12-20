using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agent.Models
{
    public class DownloadTaskResponse : TaskResponse
    {
        public DownloadTaskResponseData download { get; set; }
        public override string ToJson()
        {
            return JsonSerializer.Serialize(this, DownloadTaskResponseJsonContext.Default.DownloadTaskResponse);
        }
    }
    [JsonSerializable(typeof(DownloadTaskResponse))]
    [JsonSerializable(typeof(string))]
    [JsonSerializable(typeof(int))]
    public partial class DownloadTaskResponseJsonContext : JsonSerializerContext
    {
    }

    public class DownloadTaskResponseData
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int total_chunks { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? full_path { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? filename { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int chunk_num { get; set; }
        public bool is_screenshot { get; set; } = false;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? file_id { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? host { get; set; } = "";
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? chunk_data { get; set; }
    }
}
