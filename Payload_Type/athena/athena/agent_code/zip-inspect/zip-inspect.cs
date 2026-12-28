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

        [JsonPropertyName("is_archive")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsArchive { get; set; }

        [JsonPropertyName("archive_path")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ArchivePath { get; set; }

        [JsonPropertyName("depth")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int Depth { get; set; }

        [JsonPropertyName("inspect_error")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? InspectError { get; set; }
    }

    internal sealed class ZipInspectOutput
    {
        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        [JsonPropertyName("entries")]
        public List<ZipInspectEntry> Entries { get; set; } = new();

        [JsonPropertyName("truncated")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Truncated { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(ZipInspectOutput))]
    [JsonSerializable(typeof(ZipInspectEntry))]
    internal partial class ZipInspectJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        private const int MaxNestedDepth = 5;
        private const int MaxTotalEntries = 10_000;
        private const long MaxEmbeddedZipBytes = 64L * 1024 * 1024;
        private const int CopyBufferSize = 81_920;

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
                bool truncated = false;
                using (ZipArchive archive = ZipFile.OpenRead(path))
                {
                    InspectArchive(archive, parentArchivePath: null, depth: 0, entries, ref truncated);
                }

                var output = new ZipInspectOutput
                {
                    Path = path,
                    Entries = entries,
                    Truncated = truncated,
                };

                _messageManager.WriteJson(
                    taskId,
                    output,
                    ZipInspectJsonContext.Default.ZipInspectOutput,
                    MessageManagerExtensions.CreateEventMap("fo", path));
            }
            catch (Exception e)
            {
                _messageManager.WriteError(taskId, e.Message, "zip_inspect_error");
            }
        }

        private static void InspectArchive(
            ZipArchive archive,
            string? parentArchivePath,
            int depth,
            List<ZipInspectEntry> entries,
            ref bool truncated)
        {
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (entries.Count >= MaxTotalEntries)
                {
                    truncated = true;
                    return;
                }

                ZipInspectEntry model = CreateEntryModel(entry, parentArchivePath, depth);
                entries.Add(model);

                if (model.IsArchive)
                {
                    InspectEmbeddedArchive(entry, model, depth + 1, entries, ref truncated);
                }
            }
        }

        private static ZipInspectEntry CreateEntryModel(ZipArchiveEntry entry, string? parentArchivePath, int depth)
        {
            bool isDirectory = IsDirectoryEntry(entry);
            bool isArchive = !isDirectory && entry.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            string fullName = string.IsNullOrEmpty(parentArchivePath)
                ? entry.FullName
                : $"{parentArchivePath}!/{entry.FullName}";

            return new ZipInspectEntry
            {
                FullName = fullName,
                Name = entry.Name,
                Length = entry.Length,
                CompressedLength = entry.CompressedLength,
                LastWriteTime = entry.LastWriteTime.ToUniversalTime().ToString("O"),
                IsDirectory = isDirectory,
                IsArchive = isArchive,
                ArchivePath = parentArchivePath,
                Depth = depth,
            };
        }

        private static bool IsDirectoryEntry(ZipArchiveEntry entry)
        {
            return string.IsNullOrEmpty(entry.Name)
                && (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'));
        }

        private static void InspectEmbeddedArchive(
            ZipArchiveEntry entry,
            ZipInspectEntry model,
            int nextDepth,
            List<ZipInspectEntry> entries,
            ref bool truncated)
        {
            if (nextDepth > MaxNestedDepth)
            {
                model.InspectError = $"Exceeded max nested archive depth ({MaxNestedDepth}).";
                return;
            }

            if (!TryReadBoundedEntry(entry, out MemoryStream? buffer, out string? readError) || buffer is null)
            {
                model.InspectError = readError;
                return;
            }

            using (buffer)
            {
                try
                {
                    using ZipArchive nestedArchive = new ZipArchive(buffer, ZipArchiveMode.Read, leaveOpen: false);
                    InspectArchive(nestedArchive, model.FullName, nextDepth, entries, ref truncated);
                }
                catch (Exception e)
                {
                    model.InspectError = e.Message;
                }
            }
        }

        private static bool TryReadBoundedEntry(ZipArchiveEntry entry, out MemoryStream? buffer, out string? error)
        {
            buffer = null;
            error = null;

            if (entry.Length > MaxEmbeddedZipBytes)
            {
                error = $"Embedded archive exceeds max size ({MaxEmbeddedZipBytes} bytes).";
                return false;
            }

            MemoryStream? ms = null;
            try
            {
                ms = new MemoryStream();
                using Stream entryStream = entry.Open();
                byte[] chunk = new byte[CopyBufferSize];
                long totalRead = 0;
                int bytesRead;

                while ((bytesRead = entryStream.Read(chunk, 0, chunk.Length)) > 0)
                {
                    totalRead += bytesRead;
                    if (totalRead > MaxEmbeddedZipBytes)
                    {
                        ms.Dispose();
                        error = $"Embedded archive exceeds max size ({MaxEmbeddedZipBytes} bytes).";
                        return false;
                    }

                    ms.Write(chunk, 0, bytesRead);
                }

                ms.Position = 0;
                buffer = ms;
                return true;
            }
            catch (Exception e)
            {
                ms?.Dispose();
                error = e.Message;
                return false;
            }
        }
    }
}
