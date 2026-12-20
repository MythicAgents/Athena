using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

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

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(ZipDlOutput))]
    internal partial class ZipDlOutputJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IFilePlugin
    {
        private const long MaxInMemoryZipBytes = 1073741824;
        public string Name => "zip-download";
        private readonly IMessageManager _messageManager;
        private readonly IAgentConfig _agentConfig;
        private readonly ConcurrentDictionary<string, Stream> _streams = new();
        private readonly ConcurrentDictionary<string, ServerDownloadJob> _downloadJobs = new();

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
            _agentConfig = config;
        }

        private static long GetFolderSize(DirectoryInfo directoryInfo)
        {
            long totalSize = 0;
            FileInfo[] files = directoryInfo.GetFiles("*", SearchOption.AllDirectories);

            foreach (FileInfo file in files)
            {
                totalSize += file.Length;
            }

            return totalSize;
        }

        public Task Execute(ServerJob job)
        {
            Stream? createdStream = null;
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

                long directorySize = GetFolderSize(dirInfo);

                if (args.write)
                {
                    ZipFile.CreateFromDirectory(args.source, args.destination, CompressionLevel.SmallestSize, false);
                    createdStream = File.OpenRead(args.destination);
                }
                else
                {
                    if (directorySize > MaxInMemoryZipBytes && !args.force)
                    {
                        _messageManager.WriteError(
                            job.task.id,
                            $"This zip is gonna be pretty big, the folder is ({directorySize}) bytes, consider specifying write=true to flush to disk first, or specify force=true to specify force it to be in memory",
                            "size_limit_exceeded");
                        return Task.CompletedTask;
                    }

                    var memStream = new MemoryStream();
                    createdStream = memStream;
                    ZipFile.CreateFromDirectory(args.source, memStream, CompressionLevel.SmallestSize, false);
                }

                if (!_streams.TryAdd(job.task.id, createdStream))
                {
                    createdStream.Dispose();
                    createdStream = null;
                    _messageManager.WriteError(job.task.id, "Failed to register download stream.", "zip_dl_error");
                    return Task.CompletedTask;
                }

                long streamLength = createdStream.Length;
                createdStream = null; // Ownership transferred to _streams
                StartSendFile(job, _agentConfig.chunk_size, streamLength, dirInfo.Name);
            }
            catch (Exception e)
            {
                createdStream?.Dispose();
                _messageManager.WriteError(job.task.id, e.Message, "zip_dl_error");
                CompleteDownloadJob(job.task.id);
            }

            return Task.CompletedTask;
        }

        private void StartSendFile(ServerJob serverJob, int chunkSize, long streamSize, string fileName)
        {
            var job = new ServerDownloadJob(serverJob, $"{fileName}.zip", chunkSize)
            {
                host = Environment.MachineName,
            };

            job.total_chunks = GetTotalChunks(streamSize, chunkSize);
            if (job.total_chunks <= 0)
            {
                _messageManager.WriteError(job.task.id, "Failed calculating number of chunks.", "zip_dl_error");
                CompleteDownloadJob(job.task.id);
                return;
            }

            _downloadJobs.GetOrAdd(job.task.id, job);

            _messageManager.AddTaskResponse(new DownloadTaskResponse
            {
                user_output = SerializeProgress(null, job.path, job.host, job.total_chunks, 0, "started"),
                download = new DownloadTaskResponseData
                {
                    total_chunks = job.total_chunks,
                    full_path = job.path,
                    chunk_num = 0,
                    chunk_data = string.Empty,
                    is_screenshot = false,
                    host = job.host,
                },
                status = "processed",
                task_id = job.task.id,
                completed = false,
            });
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
                ZipDlOutput cancelledPayload = CreateProgressOutput(
                    downloadJob.file_id,
                    downloadJob.path,
                    downloadJob.host,
                    downloadJob.total_chunks,
                    downloadJob.chunk_num,
                    "cancelled");
                _messageManager.WriteJson(
                    response.task_id,
                    cancelledPayload,
                    ZipDlOutputJsonContext.Default.ZipDlOutput,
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
                    string.IsNullOrEmpty(chunk) ? "Failed reading archive chunk." : chunk,
                    "zip_dl_error");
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
                status = isCompleted ? string.Empty : $"Processed {downloadJob.chunk_num}/{downloadJob.total_chunks}",
                completed = isCompleted,
            };

            _messageManager.AddTaskResponse(downloadResponse);

            if (downloadResponse.completed)
            {
                CompleteDownloadJob(response.task_id);
            }

            return Task.CompletedTask;
        }

        private static ZipDlOutput CreateProgressOutput(
            string? fileId,
            string? path,
            string? host,
            int totalChunks,
            int chunkNum,
            string status)
        {
            return new ZipDlOutput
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
                ZipDlOutputJsonContext.Default.ZipDlOutput);
        }

        private static int GetTotalChunks(long size, int chunkSize)
        {
            if (chunkSize <= 0)
            {
                return 0;
            }

            try
            {
                return (int)Math.Ceiling((double)size / chunkSize);
            }
            catch
            {
                return 0;
            }
        }

        public void CompleteDownloadJob(string task_id)
        {
            _downloadJobs.TryRemove(task_id, out _);

            if (_streams.TryRemove(task_id, out Stream? stream) && stream is not null)
            {
                stream.Dispose();
            }

            _messageManager.CompleteJob(task_id);
        }

        public bool TryHandleNextChunk(ServerDownloadJob job, out string chunk)
        {
            chunk = string.Empty;

            if (!_streams.TryGetValue(job.task.id, out Stream? stream) || stream is null)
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

                if (remainingBytes <= job.chunk_size)
                {
                    job.complete = true;
                }

                byte[] buffer = new byte[bufferSize];
                stream.Seek(job.bytesRead, SeekOrigin.Begin);
                int bytesRead = stream.Read(buffer, 0, buffer.Length);
                job.bytesRead += bytesRead;
                chunk = Convert.ToBase64String(buffer, 0, bytesRead);
                return true;
            }
            catch (Exception e)
            {
                job.complete = true;
                chunk = e.Message;
                return false;
            }
        }

        public ServerDownloadJob? GetJob(string task_id)
        {
            return _downloadJobs.TryGetValue(task_id, out ServerDownloadJob? job) ? job : null;
        }
    }
}
