using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agent.Models
{
    public class FileDeletedTaskResponse : TaskResponse
    {
        public List<DeletedFile> removed_files { get; set; } = new();

        public override string ToJson()
        {
            return JsonSerializer.Serialize(this, FileDeletedResponseJsonContext.Default.FileDeletedTaskResponse);
        }
    }

    [JsonSerializable(typeof(FileDeletedTaskResponse))]
    [JsonSerializable(typeof(List<DeletedFile>))]
    [JsonSerializable(typeof(DeletedFile))]
    [JsonSerializable(typeof(string))]
    [JsonSerializable(typeof(bool))]
    public partial class FileDeletedResponseJsonContext : JsonSerializerContext
    {
    }

    public class DeletedFile
    {
        public string host { get; set; } = string.Empty;
        public string path { get; set; } = string.Empty;
    }
}
