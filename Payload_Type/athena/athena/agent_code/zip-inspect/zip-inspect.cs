using System.IO.Compression;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using zip_inspect;

namespace Agent
{
    internal sealed class ZipInspectEntry
    {
        [JsonPropertyName("full_name")]
        public string FullName { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("length")]
        public long Length { get; set; }

        [JsonPropertyName("compressed_length")]
        public long CompressedLength { get; set; }

        [JsonPropertyName("last_write_time")]
        public string LastWriteTime { get; set; } = string.Empty;

        [JsonPropertyName("is_directory")]
        public bool IsDirectory { get; set; }
    }

    internal sealed class ZipInspectOutput
    {
        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        [JsonPropertyName("entries")]
        public List<ZipInspectEntry> Entries { get; set; } = new();
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(ZipInspectOutput))]
    [JsonSerializable(typeof(ZipInspectEntry))]
    internal partial class ZipInspectJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "zip-inspect";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            ZipInspectArgs? args;
            try
            {
                args = WireJson.Deserialize<ZipInspectArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (args is null)
            {
                _messageManager.WriteError(job.task.id, "Invalid parameters.", "invalid_arguments");
                return Task.CompletedTask;
            }

            string cleanPath = PathHelper.ExpandPath(args.path);
            if (string.IsNullOrEmpty(cleanPath))
            {
                _messageManager.WriteError(job.task.id, "Missing path parameter.", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (!File.Exists(cleanPath))
            {
                _messageManager.WriteError(job.task.id, $"Zipfile does not exist: {cleanPath}", "not_found");
                return Task.CompletedTask;
            }

            if (!cleanPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                _messageManager.WriteError(job.task.id, "Only zip supported right now.", "unsupported_format");
                return Task.CompletedTask;
            }

            ExtractZip(cleanPath, job.task.id);
            return Task.CompletedTask;
        }

        private void ExtractZip(string path, string taskId)
        {
            try
            {
                var entries = new List<ZipInspectEntry>();
                using (ZipArchive archive = ZipFile.OpenRead(path))
                {
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        bool isDirectory = string.IsNullOrEmpty(entry.Name) &&
                            (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'));

                        entries.Add(new ZipInspectEntry
                        {
                            FullName = entry.FullName,
                            Name = entry.Name,
                            Length = entry.Length,
                            CompressedLength = entry.CompressedLength,
                            LastWriteTime = entry.LastWriteTime.ToUniversalTime().ToString("O"),
                            IsDirectory = isDirectory,
                        });
                    }
                }

                var output = new ZipInspectOutput
                {
                    Path = path,
                    Entries = entries,
                };

                _messageManager.WriteJson(taskId, output, ZipInspectJsonContext.Default.ZipInspectOutput);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(taskId, e.Message, "zip_inspect_error");
            }
        }
    }
}
