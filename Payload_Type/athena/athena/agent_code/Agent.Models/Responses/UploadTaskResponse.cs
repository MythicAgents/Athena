using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agent.Models
{
    public class UploadTaskResponse : TaskResponse
    {
        public UploadTaskResponseData upload { get; set; }
        public override string ToJson()
        {
            return JsonSerializer.Serialize(this, UploadTaskResponseJsonContext.Default.UploadTaskResponse);
        }
    }
    [JsonSerializable(typeof(UploadTaskResponse))]
    [JsonSerializable(typeof(string))]
    [JsonSerializable(typeof(int))]
    public partial class UploadTaskResponseJsonContext : JsonSerializerContext
    {
    }

    public class UploadTaskResponseData
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int chunk_size { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int chunk_num { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? file_id { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? full_path { get; set; }
    }
}
