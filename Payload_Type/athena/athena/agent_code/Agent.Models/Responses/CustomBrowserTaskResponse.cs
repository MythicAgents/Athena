using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agent.Models
{
    /// <summary>
    /// Task response payload that populates a Mythic 3.3+ Custom Browser tree/table view
    /// alongside structured <c>user_output</c>.
    /// </summary>
    public class CustomBrowserTaskResponse : TaskResponse
    {
        [JsonPropertyName("custom_browser")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public CustomBrowserData? custom_browser { get; set; }

        public override string ToJson()
        {
            return JsonSerializer.Serialize(this, CustomBrowserResponseJsonContext.Default.CustomBrowserTaskResponse);
        }
    }

    public sealed class CustomBrowserData
    {
        [JsonPropertyName("browser_name")]
        public string BrowserName { get; set; } = string.Empty;

        [JsonPropertyName("host")]
        public string Host { get; set; } = string.Empty;

        [JsonPropertyName("entries")]
        public List<CustomBrowserEntry> Entries { get; set; } = new();
    }

    public sealed class CustomBrowserEntry
    {
        [JsonPropertyName("full_path")]
        public string FullPath { get; set; } = string.Empty;

        [JsonPropertyName("display_path")]
        public string DisplayPath { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("is_file")]
        public bool IsFile { get; set; }

        [JsonPropertyName("has_children")]
        public bool HasChildren { get; set; }

        [JsonPropertyName("metadata")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? Metadata { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(CustomBrowserTaskResponse))]
    [JsonSerializable(typeof(CustomBrowserData))]
    [JsonSerializable(typeof(CustomBrowserEntry))]
    [JsonSerializable(typeof(List<CustomBrowserEntry>))]
    [JsonSerializable(typeof(Dictionary<string, string>))]
    public partial class CustomBrowserResponseJsonContext : JsonSerializerContext
    {
    }
}
