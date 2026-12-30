using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    internal sealed class ZipDlOutput
    {
        [JsonPropertyName("file_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? FileId { get; set; }

        [JsonPropertyName("path")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Path { get; set; }

        [JsonPropertyName("host")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Host { get; set; }

        [JsonPropertyName("total_chunks")]
        public int TotalChunks { get; set; }

        [JsonPropertyName("chunk_num")]
        public int ChunkNum { get; set; }

        [JsonPropertyName("bytes_read")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? BytesRead { get; set; }

        [JsonPropertyName("sha256")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Sha256 { get; set; }

        [JsonPropertyName("skipped_files")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int SkippedFiles { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(ZipDlOutput))]
    internal partial class ZipDlOutputJsonContext : JsonSerializerContext
    {
    }

    internal sealed class ZipDownloadJobState : IDisposable
    {
        private bool _disposed;
        public object SyncLock { get; } = new();
        public ServerDownloadJob Job { get; }
        public Stream? Stream { get; private set; }
        public string? StagedFilePath { get; }
        public bool DeleteStagedFileOnDispose { get; }
        public int SkippedFiles { get; }
        public IncrementalHash Hasher { get; } = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private CancellationTokenRegistration _cancelRegistration;

        public void SetCancelRegistration(CancellationTokenRegistration registration)
        {
            bool shouldDispose = false;
            lock (SyncLock)
            {
                if (_disposed)
                {
                    shouldDispose = true;
                }
                else
                {
                    _cancelRegistration = registration;
                }
            }

            if (shouldDispose)
            {
                registration.Dispose();
            }
        }

        public ZipDownloadJobState(
            ServerDownloadJob job,
            Stream stream,
            string? stagedFilePath,
            bool deleteStagedFileOnDispose,
            int skippedFiles)
        {
            Job = job;
            Stream = stream;
            StagedFilePath = stagedFilePath;
            DeleteStagedFileOnDispose = deleteStagedFileOnDispose;
            SkippedFiles = skippedFiles;
        }

        public void CloseStreamAndCleanupIfConfigured()
        {
            lock (SyncLock)
            {
                CloseAndCleanupLocked();
            }
        }

        public void Dispose()
        {
            CancellationTokenRegistration registration;
            lock (SyncLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                registration = _cancelRegistration;
                _cancelRegistration = default;
                Hasher.Dispose();
                CloseAndCleanupLocked();
            }

            // Dispose outside SyncLock to avoid deadlocking against the cancellation callback.
            registration.Dispose();
        }

        private void CloseAndCleanupLocked()
        {
            Stream?.Dispose();
            Stream = null;

            if (DeleteStagedFileOnDispose && !string.IsNullOrEmpty(StagedFilePath))
            {
                try
                {
                    File.Delete(StagedFilePath);
                }
                catch
                {
                }
            }
        }
    }

    public class Plugin : IFilePlugin
    {
        private const long MaxInMemoryZipBytes = 1073741824;
        public string Name => "zip-download";
        private readonly IMessageManager _messageManager;
        private readonly IAgentConfig _agentConfig;
        private readonly ConcurrentDictionary<string, ZipDownloadJobState> _jobs = new();

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
            _agentConfig = config;
        }

        private static long GetFolderSize(DirectoryInfo directoryInfo)
        {
            long totalSize = 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };

            foreach (FileInfo file in directoryInfo.EnumerateFiles("*", options))
            {
                try
                {
                    totalSize += file.Length;
                }
                catch
                {
                }
            }

            return totalSize;
        }

        private static int PopulateArchive(DirectoryInfo sourceDir, Stream destinationStream)
        {
            int skippedFiles = 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };

            using var archive = new ZipArchive(destinationStream, ZipArchiveMode.Create, leaveOpen: true);
            foreach (FileInfo file in sourceDir.EnumerateFiles("*", options))
            {
                try
                {
                    string entryName = Path.GetRelativePath(sourceDir.FullName, file.FullName).Replace('\\', '/');
                    ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.SmallestSize);
                    entry.LastWriteTime = file.LastWriteTime;
                    using FileStream input = new(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using Stream entryStream = entry.Open();
                    input.CopyTo(entryStream);
                }
                catch
                {
                    skippedFiles++;
                }
            }

            return skippedFiles;
        }

        private static string SanitizeArchiveName(DirectoryInfo dirInfo)
        {
            string rawName = dirInfo.Name.TrimEnd('\\', '/');
            if (string.IsNullOrWhiteSpace(rawName))
            {
                return "archive.zip";
            }

            char[] invalidChars = Path.GetInvalidFileNameChars();
            char[] cleaned = new char[rawName.Length];
            for (int i = 0; i < rawName.Length; i++)
            {
                char ch = rawName[i];
                cleaned[i] = (ch == ':' || Array.IndexOf(invalidChars, ch) >= 0) ? '_' : ch;
            }

            string name = new string(cleaned).Trim('_');
            return string.IsNullOrEmpty(name) ? "archive.zip" : $"{name}.zip";
        }

        public Task Execute(ServerJob job)
        {
            Stream? createdStream = null;
            string? createdStagedPath = null;
            try
            {
                ZipDlArgs? args;
                try
                {
                    args = WireJson.Deserialize<ZipDlArgs>(job.task.parameters);
                }
                catch (Exception e)
                {
                    _messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                    return Task.CompletedTask;
                }

                if (args is null || string.IsNullOrEmpty(args.source))
                {
                    _messageManager.WriteError(job.task.id, "Invalid parameters.", "invalid_arguments");
                    return Task.CompletedTask;
                }

                if (!string.IsNullOrEmpty(args.destination))
                {
                    args.write = true;
                }

                if (!args.Validate())
                {
                    _messageManager.WriteError(job.task.id, "Destination path is required when write=true.", "invalid_arguments");
                    return Task.CompletedTask;
                }

                var dirInfo = new DirectoryInfo(args.source);
                if (!dirInfo.Exists)
                {
                    _messageManager.WriteError(job.task.id, "Directory doesn't exist.", "not_found");
                    return Task.CompletedTask;
                }

                int skippedFiles;
                if (args.write)
                {
                    if (File.Exists(args.destination))
                    {
                        _messageManager.WriteError(job.task.id, "Destination already exists.", "already_exists");
                        return Task.CompletedTask;
                    }

                    using (var fileStream = new FileStream(args.destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        createdStagedPath = args.destination;
                        skippedFiles = PopulateArchive(dirInfo, fileStream);
                    }

                    createdStream = File.OpenRead(args.destination);
                }
                else
                {
                    long directorySize = GetFolderSize(dirInfo);
                    if (directorySize > MaxInMemoryZipBytes && !args.force)
                    {
                        _messageManager.WriteError(
                            job.task.id,
                            $"This zip is gonna be pretty big, the folder is ({directorySize}) bytes, consider specifying destination to stage to disk first, or specify force=true to force it to be in memory",
                            "size_limit_exceeded");
                        return Task.CompletedTask;
                    }

                    var memStream = new MemoryStream();
                    createdStream = memStream;
                    skippedFiles = PopulateArchive(dirInfo, memStream);
                    memStream.Position = 0;
                }

                int effectiveChunkSize = args.chunk_size > 0 ? args.chunk_size : _agentConfig.chunk_size;
                long streamLength = createdStream.Length;
                string archiveFileName = SanitizeArchiveName(dirInfo);
                var downloadJob = new ServerDownloadJob(job, archiveFileName, effectiveChunkSize)
                {
                    host = Environment.MachineName,
                    snapshotLength = streamLength,
                    total_chunks = FileTransferHelper.CalculateTotalChunks(streamLength, effectiveChunkSize),
                };

                if (downloadJob.total_chunks <= 0)
                {
                    createdStream.Dispose();
                    createdStream = null;
                    _messageManager.WriteError(job.task.id, "Failed calculating number of chunks.", "zip_dl_error");
                    return Task.CompletedTask;
                }

                var state = new ZipDownloadJobState(
                    downloadJob,
                    createdStream,
                    createdStagedPath,
                    deleteStagedFileOnDispose: args.write && args.cleanup,
                    skippedFiles);
                createdStream = null;
                createdStagedPath = null;

                if (!_jobs.TryAdd(job.task.id, state))
                {
                    state.Dispose();
                    _messageManager.WriteError(job.task.id, "Failed to register download stream.", "zip_dl_error");
                    return Task.CompletedTask;
                }

                state.SetCancelRegistration(downloadJob.cancellationtokensource.Token.Register(state.CloseStreamAndCleanupIfConfigured));

                Dictionary<string, string> processResponse = args.write
                    ? MessageManagerExtensions.CreateEventsMap(
                        ("fo", dirInfo.FullName, null),
                        ("fw", args.destination, null))
                    : MessageManagerExtensions.CreateEventMap("fo", dirInfo.FullName);

                _messageManager.AddTaskResponse(new DownloadTaskResponse
                {
                    user_output = SerializeProgress(downloadJob, "started", skippedFiles),
                    download = new DownloadTaskResponseData
                    {
                        total_chunks = downloadJob.total_chunks,
                        full_path = downloadJob.path,
                        chunk_num = 0,
                        chunk_data = string.Empty,
                        is_screenshot = false,
                        host = downloadJob.host,
                    },
                    status = "processed",
                    task_id = downloadJob.task.id,
                    completed = false,
                    process_response = processResponse,
                });
            }
            catch (Exception e)
            {
                createdStream?.Dispose();
                if (!string.IsNullOrEmpty(createdStagedPath))
                {
                    try { File.Delete(createdStagedPath); } catch { }
                }

                _messageManager.WriteError(job.task.id, e.Message, "zip_dl_error");
            }

            return Task.CompletedTask;
        }

        public Task HandleNextMessage(ServerTaskingResponse response)
        {
            if (!_jobs.TryGetValue(response.task_id, out ZipDownloadJobState? state))
            {
                _messageManager.WriteError(response.task_id, "Failed to get download job.", "not_found");
                return Task.CompletedTask;
            }

            bool shouldCompleteJob;
            DownloadTaskResponse? downloadResponse;
            lock (state.SyncLock)
            {
                (downloadResponse, shouldCompleteJob) = ProcessNextMessageLocked(state, response);
            }

            if (downloadResponse is not null)
            {
                _messageManager.AddTaskResponse(downloadResponse);
            }

            if (shouldCompleteJob)
            {
                CompleteDownloadJob(response.task_id);
            }

            return Task.CompletedTask;
        }

        private (DownloadTaskResponse? Response, bool CompleteJob) ProcessNextMessageLocked(
            ZipDownloadJobState state,
            ServerTaskingResponse response)
        {
            ServerDownloadJob downloadJob = state.Job;

            if (response.status != "success")
            {
                _messageManager.WriteError(response.task_id, "An error occurred while communicating with the server.", "server_error");
                return (null, true);
            }

            if (string.IsNullOrEmpty(downloadJob.file_id) && !string.IsNullOrEmpty(response.file_id))
            {
                downloadJob.file_id = response.file_id;
            }

            if (downloadJob.cancellationtokensource.IsCancellationRequested)
            {
                _messageManager.WriteJson(
                    response.task_id,
                    CreateProgressOutput(downloadJob, "cancelled", state.SkippedFiles),
                    ZipDlOutputJsonContext.Default.ZipDlOutput,
                    completed: true,
                    status: "error");
                return (null, true);
            }

            if (string.IsNullOrEmpty(downloadJob.file_id))
            {
                _messageManager.WriteError(response.task_id, "Server did not return a file_id.", "server_error");
                return (null, true);
            }

            downloadJob.chunk_num++;
            bool isCompleted = downloadJob.chunk_num == downloadJob.total_chunks;

            if (!TryReadNextChunkLocked(state, out string chunk, out string error))
            {
                _messageManager.WriteError(response.task_id, error, "zip_dl_error");
                return (null, true);
            }

            string? sha256 = isCompleted
                ? Convert.ToHexString(state.Hasher.GetHashAndReset()).ToLowerInvariant()
                : null;

            var downloadResponse = new DownloadTaskResponse
            {
                task_id = response.task_id,
                user_output = isCompleted
                    ? SerializeProgress(downloadJob, "completed", state.SkippedFiles, downloadJob.bytesRead, sha256)
                    : string.Empty,
                download = new DownloadTaskResponseData
                {
                    is_screenshot = false,
                    host = downloadJob.host,
                    file_id = downloadJob.file_id,
                    full_path = downloadJob.path,
                    chunk_num = downloadJob.chunk_num,
                    chunk_data = chunk,
                },
                status = isCompleted
                    ? string.Empty
                    : FileTransferHelper.FormatProgressBar(downloadJob.chunk_num, downloadJob.total_chunks),
                completed = isCompleted,
            };

            return (downloadResponse, isCompleted);
        }

        private static bool TryReadNextChunkLocked(ZipDownloadJobState state, out string chunk, out string error)
        {
            chunk = string.Empty;
            error = string.Empty;
            ServerDownloadJob job = state.Job;

            try
            {
                if (job.snapshotLength == 0)
                {
                    job.complete = true;
                    return true;
                }

                int toRead = (int)Math.Min(job.chunk_size, job.snapshotLength - job.bytesRead);
                chunk = FileTransferHelper.ReadChunkBase64(state.Stream!, job.bytesRead, toRead, out int bytesRead, state.Hasher);
                if (bytesRead == 0)
                {
                    job.complete = true;
                    error = "Failed reading archive chunk.";
                    return false;
                }

                job.bytesRead += bytesRead;
                if (job.bytesRead >= job.snapshotLength)
                {
                    job.complete = true;
                }

                return true;
            }
            catch (Exception e)
            {
                job.complete = true;
                error = e.Message;
                return false;
            }
        }

        private static ZipDlOutput CreateProgressOutput(
            ServerDownloadJob job,
            string status,
            int skippedFiles,
            long? bytesRead = null,
            string? sha256 = null)
        {
            return new ZipDlOutput
            {
                FileId = string.IsNullOrEmpty(job.file_id) ? null : job.file_id,
                Path = string.IsNullOrEmpty(job.path) ? null : job.path,
                Host = string.IsNullOrEmpty(job.host) ? null : job.host,
                TotalChunks = job.total_chunks,
                ChunkNum = job.chunk_num,
                BytesRead = bytesRead,
                Sha256 = sha256,
                SkippedFiles = skippedFiles,
                Status = status,
            };
        }

        private static string SerializeProgress(
            ServerDownloadJob job,
            string status,
            int skippedFiles,
            long? bytesRead = null,
            string? sha256 = null)
        {
            return JsonSerializer.Serialize(
                CreateProgressOutput(job, status, skippedFiles, bytesRead, sha256),
                ZipDlOutputJsonContext.Default.ZipDlOutput);
        }

        public void CompleteDownloadJob(string task_id)
        {
            if (_jobs.TryRemove(task_id, out ZipDownloadJobState? state))
            {
                state.Dispose();
            }

            _messageManager.CompleteJob(task_id);
        }

        public ServerDownloadJob? GetJob(string task_id)
        {
            return _jobs.TryGetValue(task_id, out ZipDownloadJobState? state) ? state.Job : null;
        }
    }
}
