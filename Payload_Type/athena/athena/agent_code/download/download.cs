using System.Collections.Concurrent;
using System.Net;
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

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(DownloadOutput))]
    internal partial class DownloadOutputJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IFilePlugin
    {
        public string Name => "download";
        private const int StatusBarWidth = 50;
        private readonly IMessageManager _messageManager;
        private readonly IAgentConfig _config;
        private readonly ConcurrentDictionary<string, ServerDownloadJob> _downloadJobs = new();
        private readonly ConcurrentDictionary<string, FileStream> _streams = new();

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

            string message = string.Empty;
            if (args is null || !args.Validate(out message))
            {
                string errorText = string.IsNullOrEmpty(message) ? "Invalid parameters" : message;
                string code = errorText.StartsWith("File doesn't exist", StringComparison.OrdinalIgnoreCase)
                    ? "not_found"
                    : "invalid_arguments";
                _messageManager.WriteError(job.task.id, errorText, code);
                return Task.CompletedTask;
            }

            var downloadJob = new ServerDownloadJob(job, args.path, _config.chunk_size)
            {
                host = PathHelper.IsRemoteWindowsHost(args.host)
                    ? args.host.Trim().TrimStart('\\')
                    : (string.IsNullOrWhiteSpace(args.host) ? Dns.GetHostName() : args.host.Trim()),
            };

            downloadJob.total_chunks = GetTotalChunks(downloadJob);
            if (downloadJob.total_chunks <= 0)
            {
                _messageManager.WriteError(job.task.id, "Failed calculating number of messages", "download_error");
                CompleteDownloadJob(job.task.id);
                return Task.CompletedTask;
            }

            try
            {
                var stream = new FileStream(downloadJob.path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (!_streams.TryAdd(job.task.id, stream))
                {
                    stream.Dispose();
                    _messageManager.WriteError(job.task.id, "Failed to register download stream.", "download_error");
                    CompleteDownloadJob(job.task.id);
                    return Task.CompletedTask;
                }
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "download_error");
                CompleteDownloadJob(job.task.id);
                return Task.CompletedTask;
            }

            _downloadJobs.GetOrAdd(job.task.id, downloadJob);

            _messageManager.AddTaskResponse(new DownloadTaskResponse
            {
                user_output = SerializeProgress(null, downloadJob.path, downloadJob.host, downloadJob.total_chunks, 0, "started"),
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
            });

            return Task.CompletedTask;
        }

        public Task HandleNextMessage(ServerTaskingResponse response)
        {
            ServerDownloadJob? downloadJob = GetJob(response.task_id);
            if (downloadJob is null)
            {
                _messageManager.WriteError(response.task_id, "Failed to get download job.", "not_found");
                return Task.CompletedTask;
            }

            if (response.status != "success")
            {
                _messageManager.WriteError(response.task_id, "An error occurred while communicating with the server.", "server_error");
                CompleteDownloadJob(response.task_id);
                return Task.CompletedTask;
            }

            if (downloadJob.cancellationtokensource.IsCancellationRequested)
            {
                DownloadOutput cancelledPayload = CreateProgressOutput(
                    downloadJob.file_id,
                    downloadJob.path,
                    downloadJob.host,
                    downloadJob.total_chunks,
                    downloadJob.chunk_num,
                    "cancelled");
                _messageManager.WriteJson(
                    response.task_id,
                    cancelledPayload,
                    DownloadOutputJsonContext.Default.DownloadOutput,
                    completed: true,
                    status: "error");
                CompleteDownloadJob(response.task_id);
                return Task.CompletedTask;
            }

            if (string.IsNullOrEmpty(downloadJob.file_id))
            {
                downloadJob.file_id = response.file_id;
            }

            downloadJob.chunk_num++;
            bool isCompleted = downloadJob.chunk_num == downloadJob.total_chunks;

            if (!TryHandleNextChunk(downloadJob, out string chunk))
            {
                _messageManager.WriteError(
                    response.task_id,
                    string.IsNullOrEmpty(chunk) ? "Failed reading file chunk." : chunk,
                    "download_error");
                CompleteDownloadJob(response.task_id);
                return Task.CompletedTask;
            }

            var downloadResponse = new DownloadTaskResponse
            {
                task_id = response.task_id,
                user_output = SerializeProgress(
                    downloadJob.file_id,
                    downloadJob.path,
                    downloadJob.host,
                    downloadJob.total_chunks,
                    downloadJob.chunk_num,
                    isCompleted ? "completed" : "in_progress"),
                download = new DownloadTaskResponseData
                {
                    is_screenshot = false,
                    host = downloadJob.host,
                    file_id = downloadJob.file_id,
                    full_path = downloadJob.path,
                    chunk_num = downloadJob.chunk_num,
                    chunk_data = chunk,
                },
                status = isCompleted ? string.Empty : GetStatusBar(downloadJob.chunk_num, downloadJob.total_chunks),
                completed = isCompleted,
            };

            _messageManager.AddTaskResponse(downloadResponse);

            if (downloadResponse.completed)
            {
                CompleteDownloadJob(response.task_id);
            }

            return Task.CompletedTask;
        }

        private static DownloadOutput CreateProgressOutput(
            string? fileId,
            string? path,
            string? host,
            int totalChunks,
            int chunkNum,
            string status)
        {
            return new DownloadOutput
            {
                FileId = string.IsNullOrEmpty(fileId) ? null : fileId,
                Path = string.IsNullOrEmpty(path) ? null : path,
                Host = string.IsNullOrEmpty(host) ? null : host,
                TotalChunks = totalChunks,
                ChunkNum = chunkNum,
                Status = status,
            };
        }

        private static string SerializeProgress(
            string? fileId,
            string? path,
            string? host,
            int totalChunks,
            int chunkNum,
            string status)
        {
            return JsonSerializer.Serialize(
                CreateProgressOutput(fileId, path, host, totalChunks, chunkNum, status),
                DownloadOutputJsonContext.Default.DownloadOutput);
        }

        private static int GetTotalChunks(ServerDownloadJob job)
        {
            if (job.chunk_size <= 0)
            {
                return 0;
            }

            try
            {
                var fi = new FileInfo(job.path);
                return (int)Math.Ceiling((double)fi.Length / job.chunk_size);
            }
            catch
            {
                return 0;
            }
        }

        public void CompleteDownloadJob(string task_id)
        {
            _downloadJobs.TryRemove(task_id, out _);

            if (_streams.TryRemove(task_id, out FileStream? stream) && stream is not null)
            {
                stream.Dispose();
            }

            _messageManager.CompleteJob(task_id);
        }

        public bool TryHandleNextChunk(ServerDownloadJob job, out string chunk)
        {
            chunk = string.Empty;

            if (!_streams.TryGetValue(job.task.id, out FileStream? stream) || stream is null)
            {
                chunk = "No stream available.";
                return false;
            }

            try
            {
                long streamLength = stream.Length;
                long totalBytesRead = (long)job.chunk_size * (job.chunk_num - 1);
                long remainingBytes = streamLength - totalBytesRead;

                int bufferSize = (int)Math.Min(job.chunk_size, remainingBytes);
                if (bufferSize <= 0)
                {
                    job.complete = true;
                    return false;
                }

                byte[] buffer = new byte[bufferSize];
                stream.Seek(job.bytesRead, SeekOrigin.Begin);
                int bytesRead = stream.Read(buffer, 0, bufferSize);
                job.bytesRead += bytesRead;

                chunk = Convert.ToBase64String(buffer, 0, bytesRead);

                if (job.bytesRead >= streamLength)
                {
                    job.complete = true;
                }

                return true;
            }
            catch (Exception e)
            {
                job.complete = true;
                chunk = $"Error: {e.Message}";
                return false;
            }
        }

        public ServerDownloadJob? GetJob(string task_id)
        {
            return _downloadJobs.TryGetValue(task_id, out ServerDownloadJob? job) ? job : null;
        }

        private static string GetStatusBar(int chunk_num, int total_chunks)
        {
            double progress = total_chunks > 0 ? Math.Clamp((double)chunk_num / total_chunks, 0.0, 1.0) : 0.0;
            int filledBars = (int)(progress * StatusBarWidth);
            int emptyBars = StatusBarWidth - filledBars;

            string bar = new string('#', filledBars) + new string('-', emptyBars);
            return $"[{bar}] {progress:P0}";
        }
    }
}
