using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    internal sealed class DownloadOutput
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

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(DownloadOutput))]
    internal partial class DownloadOutputJsonContext : JsonSerializerContext
    {
    }

    internal sealed class DownloadJobState : IDisposable
    {
        private bool _disposed;
        public object SyncLock { get; } = new();
        public ServerDownloadJob Job { get; }
        public FileStream? Stream { get; private set; }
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

        public DownloadJobState(ServerDownloadJob job, FileStream stream)
        {
            Job = job;
            Stream = stream;
        }

        public void CloseStream()
        {
            lock (SyncLock)
            {
                CloseStreamLocked();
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
                CloseStreamLocked();
                Hasher.Dispose();
            }

            // Dispose outside SyncLock to avoid deadlocking against the cancellation callback.
            registration.Dispose();
        }

        private void CloseStreamLocked()
        {
            Stream?.Dispose();
            Stream = null;
        }
    }

    public class Plugin : IFilePlugin
    {
        public string Name => "download";
        private readonly IMessageManager _messageManager;
        private readonly IAgentConfig _config;
        private readonly ConcurrentDictionary<string, DownloadJobState> _jobs = new();

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
            _config = config;
        }

        public Task Execute(ServerJob job)
        {
            DownloadArgs? args;
            try
            {
                args = WireJson.Deserialize<DownloadArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (args is null)
            {
                _messageManager.WriteError(job.task.id, "Invalid parameters", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (!args.Validate(out string message, out string errorCode))
            {
                _messageManager.WriteError(job.task.id, message, errorCode);
                return Task.CompletedTask;
            }

            int effectiveChunkSize = args.chunk_size > 0 ? args.chunk_size : _config.chunk_size;
            var downloadJob = new ServerDownloadJob(job, args.path, effectiveChunkSize)
            {
                host = args.host,
            };

            FileStream? stream = null;
            try
            {
                stream = new FileStream(downloadJob.path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                downloadJob.snapshotLength = stream.Length;
                downloadJob.total_chunks = FileTransferHelper.CalculateTotalChunks(downloadJob.snapshotLength, downloadJob.chunk_size);
                if (downloadJob.total_chunks <= 0)
                {
                    stream.Dispose();
                    _messageManager.WriteError(job.task.id, "Failed calculating number of messages", "download_error");
                    return Task.CompletedTask;
                }

                var state = new DownloadJobState(downloadJob, stream);
                stream = null;

                if (!_jobs.TryAdd(job.task.id, state))
                {
                    state.Dispose();
                    _messageManager.WriteError(job.task.id, "Failed to register download stream.", "download_error");
                    return Task.CompletedTask;
                }

                // Release the file handle immediately if the job is killed, even if the server never sends another response.
                state.SetCancelRegistration(downloadJob.cancellationtokensource.Token.Register(state.CloseStream));
            }
            catch (Exception e)
            {
                stream?.Dispose();
                _messageManager.WriteError(job.task.id, e.Message, "download_error");
                return Task.CompletedTask;
            }

            _messageManager.AddTaskResponse(new DownloadTaskResponse
            {
                user_output = SerializeProgress(downloadJob, "started"),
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
                task_id = job.task.id,
                completed = false,
                process_response = MessageManagerExtensions.CreateEventMap("fo", downloadJob.path, downloadJob.host),
            });

            return Task.CompletedTask;
        }

        public Task HandleNextMessage(ServerTaskingResponse response)
        {
            if (!_jobs.TryGetValue(response.task_id, out DownloadJobState? state))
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
            DownloadJobState state,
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
                    CreateProgressOutput(downloadJob, "cancelled"),
                    DownloadOutputJsonContext.Default.DownloadOutput,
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
                _messageManager.WriteError(response.task_id, error, "download_error");
                return (null, true);
            }

            string? sha256 = isCompleted
                ? Convert.ToHexString(state.Hasher.GetHashAndReset()).ToLowerInvariant()
                : null;

            var downloadResponse = new DownloadTaskResponse
            {
                task_id = response.task_id,
                user_output = isCompleted
                    ? SerializeProgress(downloadJob, "completed", downloadJob.bytesRead, sha256)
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

        private static bool TryReadNextChunkLocked(DownloadJobState state, out string chunk, out string error)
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
                    error = "File truncated during download (unexpected end of file).";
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
                error = $"Error: {e.Message}";
                return false;
            }
        }

        private static DownloadOutput CreateProgressOutput(
            ServerDownloadJob job,
            string status,
            long? bytesRead = null,
            string? sha256 = null)
        {
            return new DownloadOutput
            {
                FileId = string.IsNullOrEmpty(job.file_id) ? null : job.file_id,
                Path = string.IsNullOrEmpty(job.path) ? null : job.path,
                Host = string.IsNullOrEmpty(job.host) ? null : job.host,
                TotalChunks = job.total_chunks,
                ChunkNum = job.chunk_num,
                BytesRead = bytesRead,
                Sha256 = sha256,
                Status = status,
            };
        }

        private static string SerializeProgress(
            ServerDownloadJob job,
            string status,
            long? bytesRead = null,
            string? sha256 = null)
        {
            return JsonSerializer.Serialize(
                CreateProgressOutput(job, status, bytesRead, sha256),
                DownloadOutputJsonContext.Default.DownloadOutput);
        }

        public void CompleteDownloadJob(string task_id)
        {
            if (_jobs.TryRemove(task_id, out DownloadJobState? state))
            {
                state.Dispose();
            }

            _messageManager.CompleteJob(task_id);
        }

        public ServerDownloadJob? GetJob(string task_id)
        {
            return _jobs.TryGetValue(task_id, out DownloadJobState? state) ? state.Job : null;
        }
    }
}
