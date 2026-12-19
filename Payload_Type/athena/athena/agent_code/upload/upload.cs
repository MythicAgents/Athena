using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using upload;

namespace Agent
{
    internal sealed class UploadOutput
    {
        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        [JsonPropertyName("host")]
        public string Host { get; set; } = string.Empty;

        [JsonPropertyName("file_id")]
        public string FileId { get; set; } = string.Empty;

        [JsonPropertyName("bytes_written")]
        public long BytesWritten { get; set; }

        [JsonPropertyName("uploaded")]
        public bool Uploaded { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(UploadOutput))]
    internal partial class UploadOutputJsonContext : JsonSerializerContext
    {
    }

    internal sealed class UploadJobState
    {
        public string Host { get; init; } = string.Empty;
        public long BytesWritten { get; set; }
    }

    public class Plugin : IFilePlugin
    {
        public string Name => "upload";
        private const int StatusBarWidth = 50;
        private readonly IMessageManager _messageManager;
        private readonly IAgentConfig _config;
        private readonly ConcurrentDictionary<string, ServerUploadJob> _uploadJobs = new();
        private readonly ConcurrentDictionary<string, UploadJobState> _jobStates = new();
        private readonly ConcurrentDictionary<string, FileStream> _streams = new();

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
            _config = config;
        }

        public Task Execute(ServerJob job)
        {
            UploadArgs? args;
            try
            {
                args = WireJson.Deserialize<UploadArgs>(job.task.parameters);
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
                string code = errorText.StartsWith("Directory doesn't exist", StringComparison.OrdinalIgnoreCase)
                    ? "not_found"
                    : "invalid_arguments";
                _messageManager.WriteError(job.task.id, errorText, code);
                return Task.CompletedTask;
            }

            string resolvedHost = PathHelper.IsRemoteWindowsHost(args.host)
                ? args.host.Trim().TrimStart('\\')
                : (string.IsNullOrWhiteSpace(args.host) ? Dns.GetHostName() : args.host.Trim());

            var uploadJob = new ServerUploadJob(job, _config.chunk_size)
            {
                path = args.path,
                file_id = args.file,
                task = job.task,
                chunk_num = 1,
            };

            if (!_uploadJobs.TryAdd(job.task.id, uploadJob))
            {
                _messageManager.WriteError(job.task.id, "Failed to add job to tracker", "upload_error");
                return Task.CompletedTask;
            }

            _jobStates[job.task.id] = new UploadJobState { Host = resolvedHost };

            try
            {
                var stream = new FileStream(uploadJob.path, FileMode.Create, FileAccess.Write);
                if (!_streams.TryAdd(job.task.id, stream))
                {
                    stream.Dispose();
                    _messageManager.WriteError(job.task.id, "Failed to register upload stream.", "upload_error");
                    CompleteUploadJob(job.task.id);
                    return Task.CompletedTask;
                }
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "upload_error");
                CompleteUploadJob(job.task.id);
                return Task.CompletedTask;
            }

            _messageManager.AddTaskResponse(new UploadTaskResponse
            {
                task_id = job.task.id,
                upload = new UploadTaskResponseData
                {
                    chunk_size = uploadJob.chunk_size,
                    chunk_num = uploadJob.chunk_num,
                    file_id = uploadJob.file_id,
                    full_path = uploadJob.path,
                },
            });

            return Task.CompletedTask;
        }

        public Task HandleNextMessage(ServerTaskingResponse response)
        {
            ServerUploadJob? uploadJob = GetJob(response.task_id);
            if (uploadJob is null)
            {
                _messageManager.WriteError(response.task_id, "Failed to get job", "not_found");
                return Task.CompletedTask;
            }

            if (uploadJob.cancellationtokensource.IsCancellationRequested)
            {
                _messageManager.WriteError(response.task_id, "Cancellation Requested", "cancelled");
                CompleteUploadJob(response.task_id);
                return Task.CompletedTask;
            }

            if (uploadJob.total_chunks == 0)
            {
                if (response.total_chunks == 0)
                {
                    _messageManager.WriteError(response.task_id, "Failed to get number of chunks", "upload_error");
                    CompleteUploadJob(response.task_id);
                    return Task.CompletedTask;
                }

                uploadJob.total_chunks = response.total_chunks;
            }

            if (string.IsNullOrEmpty(response.chunk_data))
            {
                _messageManager.WriteError(response.task_id, "chunk data was empty.", "upload_error");
                CompleteUploadJob(response.task_id);
                return Task.CompletedTask;
            }

            byte[] chunkBytes;
            try
            {
                chunkBytes = Convert.FromBase64String(response.chunk_data);
            }
            catch (FormatException e)
            {
                _messageManager.WriteError(response.task_id, $"Failed to decode chunk data: {e.Message}", "invalid_base64");
                CompleteUploadJob(response.task_id);
                return Task.CompletedTask;
            }

            if (!TryWriteChunk(chunkBytes, response.task_id, out string writeError))
            {
                _messageManager.WriteError(response.task_id, writeError, "upload_error");
                CompleteUploadJob(response.task_id);
                return Task.CompletedTask;
            }

            UploadJobState state = _jobStates.GetOrAdd(response.task_id, _ => new UploadJobState { Host = Dns.GetHostName() });
            state.BytesWritten += chunkBytes.Length;

            uploadJob.chunk_num++;

            UploadTaskResponse ur;
            if (response.chunk_num == uploadJob.total_chunks)
            {
                string completionJson = JsonSerializer.Serialize(
                    new UploadOutput
                    {
                        Path = uploadJob.path,
                        Host = state.Host,
                        FileId = uploadJob.file_id ?? string.Empty,
                        BytesWritten = state.BytesWritten,
                        Uploaded = true,
                    },
                    UploadOutputJsonContext.Default.UploadOutput);

                ur = new UploadTaskResponse
                {
                    task_id = response.task_id,
                    user_output = completionJson,
                    upload = new UploadTaskResponseData
                    {
                        file_id = uploadJob.file_id,
                        full_path = uploadJob.path,
                    },
                    completed = true,
                };
                CompleteUploadJob(response.task_id);
            }
            else
            {
                ur = new UploadTaskResponse
                {
                    task_id = response.task_id,
                    status = GetStatusBar(uploadJob.chunk_num, uploadJob.total_chunks),
                    upload = new UploadTaskResponseData
                    {
                        chunk_num = uploadJob.chunk_num,
                        file_id = uploadJob.file_id,
                        chunk_size = uploadJob.chunk_size,
                        full_path = uploadJob.path,
                    },
                };
            }

            _messageManager.AddTaskResponse(ur);
            return Task.CompletedTask;
        }

        private void CompleteUploadJob(string task_id)
        {
            _uploadJobs.TryRemove(task_id, out _);
            _jobStates.TryRemove(task_id, out _);

            if (_streams.TryRemove(task_id, out FileStream? stream) && stream is not null)
            {
                stream.Dispose();
            }

            _messageManager.CompleteJob(task_id);
        }

        private bool TryWriteChunk(byte[] bytes, string job_id, out string error)
        {
            error = string.Empty;

            if (!_streams.TryGetValue(job_id, out FileStream? stream) || stream is null)
            {
                error = "No stream available.";
                return false;
            }

            try
            {
                stream.Write(bytes, 0, bytes.Length);
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        private ServerUploadJob? GetJob(string task_id)
        {
            return _uploadJobs.TryGetValue(task_id, out ServerUploadJob? job) ? job : null;
        }

        private static string GetStatusBar(int chunk_num, int total_chunks)
        {
            double progress = total_chunks > 0 ? Math.Clamp((double)(chunk_num - 1) / total_chunks, 0.0, 1.0) : 0.0;
            int filledBars = (int)(progress * StatusBarWidth);
            int emptyBars = StatusBarWidth - filledBars;
            string bar = new string('#', filledBars) + new string('-', emptyBars);
            return $"[{bar}] {progress:P0}";
        }
    }
}
