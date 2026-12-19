using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Models;

namespace Agent
{
    internal sealed class LsOutput
    {
        [JsonPropertyName("host")]
        public string Host { get; set; } = string.Empty;

        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("parent_path")]
        public string ParentPath { get; set; } = string.Empty;

        [JsonPropertyName("is_file")]
        public bool IsFile { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("access_time")]
        public ulong AccessTime { get; set; }

        [JsonPropertyName("modify_time")]
        public ulong ModifyTime { get; set; }

        [JsonPropertyName("permissions")]
        public Dictionary<string, string> Permissions { get; set; } = new();

        [JsonPropertyName("files")]
        public List<LsFileEntry> Files { get; set; } = new();
    }

    internal sealed class LsFileEntry
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("is_file")]
        public bool IsFile { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("access_time")]
        public ulong AccessTime { get; set; }

        [JsonPropertyName("modify_time")]
        public ulong ModifyTime { get; set; }

        [JsonPropertyName("permissions")]
        public Dictionary<string, string> Permissions { get; set; } = new();
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(LsOutput))]
    [JsonSerializable(typeof(LsFileEntry))]
    internal partial class LsOutputJsonContext : JsonSerializerContext
    {
    }

    internal static class LsOutputSerializer
    {
        internal static string Serialize(FileBrowser fileBrowser, string fullPath)
        {
            var output = new LsOutput
            {
                Host = fileBrowser.host ?? string.Empty,
                Path = fullPath ?? string.Empty,
                Name = fileBrowser.name ?? string.Empty,
                ParentPath = fileBrowser.parent_path ?? string.Empty,
                IsFile = fileBrowser.is_file,
                Size = fileBrowser.size,
                AccessTime = fileBrowser.access_time,
                ModifyTime = fileBrowser.modify_time,
                Permissions = fileBrowser.permissions ?? new Dictionary<string, string>(),
                Files = MapFiles(fileBrowser.files),
            };

            return JsonSerializer.Serialize(output, LsOutputJsonContext.Default.LsOutput);
        }

        internal static string SerializeError(string error, string? code = null)
        {
            return JsonSerializer.Serialize(
                new ErrorOutput { Error = error ?? string.Empty, Code = code },
                StructuredOutputJsonContext.Default.ErrorOutput);
        }

        private static List<LsFileEntry> MapFiles(List<FileBrowserFile>? files)
        {
            if (files is null || files.Count == 0)
            {
                return new List<LsFileEntry>();
            }

            var mapped = new List<LsFileEntry>(files.Count);
            foreach (FileBrowserFile entry in files)
            {
                mapped.Add(new LsFileEntry
                {
                    Name = entry.name ?? string.Empty,
                    IsFile = entry.is_file,
                    Size = entry.size,
                    AccessTime = entry.access_time,
                    ModifyTime = entry.modify_time,
                    Permissions = entry.permissions ?? new Dictionary<string, string>(),
                });
            }

            return mapped;
        }
    }
}
