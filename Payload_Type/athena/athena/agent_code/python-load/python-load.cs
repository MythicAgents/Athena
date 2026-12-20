using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    internal sealed class PythonLoadOutput
    {
        [JsonPropertyName("loaded")]
        public bool Loaded { get; set; }

        [JsonPropertyName("file_id")]
        public string FileId { get; set; } = string.Empty;

        [JsonPropertyName("bytes")]
        public int Bytes { get; set; }

        [JsonPropertyName("error")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Error { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(PythonLoadOutput))]
    internal partial class PythonLoadJsonContext : JsonSerializerContext
    {
    }

    internal sealed class PythonUploadState : IDisposable
    {
        private bool _disposed;
        public object SyncLock { get; } = new();
        public ServerUploadJob Job { get; }
        public MemoryStream? Buffer { get; private set; }
        public CancellationTokenRegistration CancelRegistration { get; set; }

        public PythonUploadState(ServerUploadJob job)
        {
            Job = job;
            Buffer = new MemoryStream();
        }

        public void CloseBuffer()
        {
            lock (SyncLock)
            {
                Buffer?.Dispose();
                Buffer = null;
            }
        }

        public void Dispose()
        {
            lock (SyncLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                CancelRegistration.Dispose();
                Buffer?.Dispose();
                Buffer = null;
            }
        }
    }

    public class Plugin : IFilePlugin
    {
        public string Name => "python-load";
        private readonly IMessageManager messageManager;
        private readonly IPythonManager pythonManager;
        private readonly IAgentConfig agentConfig;
        private readonly ConcurrentDictionary<string, PythonUploadState> _jobs = new();

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.pythonManager = pythonManager;
            this.agentConfig = config;
        }

        public Task Execute(ServerJob job)
        {
            PythonLoadArgs? pyArgs;
            try
            {
                pyArgs = WireJson.Deserialize<PythonLoadArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse args: {e.Message}", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (pyArgs is null || string.IsNullOrEmpty(pyArgs.file))
            {
                messageManager.WriteError(job.task.id, "Failed to parse args.", "invalid_arguments");
                return Task.CompletedTask;
            }

            var uploadJob = new ServerUploadJob(job, agentConfig.chunk_size)
            {
                file_id = pyArgs.file,
                chunk_num = 1,
            };

            var state = new PythonUploadState(uploadJob);
            if (!_jobs.TryAdd(job.task.id, state))
            {
                state.Dispose();
                messageManager.WriteError(job.task.id, "Failed to add job to tracker.", "tracker_error");
                return Task.CompletedTask;
            }

            state.CancelRegistration = uploadJob.cancellationtokensource.Token.Register(state.CloseBuffer);

            messageManager.AddTaskResponse(new UploadTaskResponse
            {
                task_id = job.task.id,
                upload = new UploadTaskResponseData
                {
                    chunk_size = uploadJob.chunk_size,
                    chunk_num = uploadJob.chunk_num,
                    file_id = uploadJob.file_id,
                    full_path = string.Empty,
                },
                user_output = string.Empty,
            });

            return Task.CompletedTask;
        }

        public Task HandleNextMessage(ServerTaskingResponse response)
        {
            if (!_jobs.TryGetValue(response.task_id, out PythonUploadState? state))
            {
                messageManager.WriteError(response.task_id, "Failed to get job", "job_not_found");
                return Task.CompletedTask;
            }

            bool shouldCleanup;
            UploadTaskResponse? ur;
            byte[]? completedContents;

            lock (state.SyncLock)
            {
                (ur, completedContents, shouldCleanup) = ProcessChunkLocked(state, response);
            }

            if (completedContents is not null)
            {
                bool loaded = false;
                string? loadError = null;
                try
                {
                    loaded = pythonManager.LoadPyLib(completedContents);
                    if (!loaded)
                    {
                        loadError = "Failed to load lib.";
                    }
                }
                catch (Exception ex)
                {
                    loaded = false;
                    loadError = ex.Message;
                }
                finally
                {
                    CleanupUploadJob(response.task_id);
                }

                string outputJson = JsonSerializer.Serialize(
                    new PythonLoadOutput
                    {
                        Loaded = loaded,
                        FileId = state.Job.file_id ?? string.Empty,
                        Bytes = completedContents.Length,
                        Error = loadError,
                    },
                    PythonLoadJsonContext.Default.PythonLoadOutput);

                ur = new UploadTaskResponse
                {
                    task_id = response.task_id,
                    upload = new UploadTaskResponseData
                    {
                        file_id = state.Job.file_id,
                        full_path = state.Job.path,
                    },
                    user_output = outputJson,
                    status = loaded ? string.Empty : "error",
                    completed = true,
                };
            }
            else if (shouldCleanup)
            {
                CleanupUploadJob(response.task_id);
            }

            if (ur is not null)
            {
                messageManager.AddTaskResponse(ur);
            }

            return Task.CompletedTask;
        }

        private (UploadTaskResponse? Response, byte[]? CompletedContents, bool ShouldCleanup) ProcessChunkLocked(
            PythonUploadState state,
            ServerTaskingResponse response)
        {
            ServerUploadJob uploadJob = state.Job;

            if (uploadJob.cancellationtokensource.IsCancellationRequested)
            {
                messageManager.WriteError(response.task_id, "Cancellation Requested", "cancelled");
                return (null, null, true);
            }

            int totalChunks = uploadJob.total_chunks;
            UploadChunkValidation validation = FileTransferHelper.ValidateUploadChunk(
                response,
                uploadJob.chunk_num,
                ref totalChunks);
            uploadJob.total_chunks = totalChunks;

            if (validation.Status == UploadChunkStatus.Duplicate)
            {
                return (BuildNextChunkRequest(response.task_id, uploadJob, uploadJob.chunk_num - 1), null, false);
            }

            if (validation.Status == UploadChunkStatus.Error)
            {
                messageManager.WriteError(response.task_id, validation.ErrorMessage, validation.ErrorCode);
                return (null, null, true);
            }

            state.Buffer!.Write(validation.Bytes, 0, validation.Bytes.Length);

            int completedChunk = uploadJob.chunk_num;
            uploadJob.chunk_num++;

            if (completedChunk == uploadJob.total_chunks)
            {
                return (null, state.Buffer.ToArray(), true);
            }

            return (BuildNextChunkRequest(response.task_id, uploadJob, completedChunk), null, false);
        }

        private static UploadTaskResponse BuildNextChunkRequest(string taskId, ServerUploadJob uploadJob, int completedChunk)
        {
            return new UploadTaskResponse
            {
                task_id = taskId,
                status = $"Processed {completedChunk}/{uploadJob.total_chunks}",
                upload = new UploadTaskResponseData
                {
                    chunk_num = uploadJob.chunk_num,
                    file_id = uploadJob.file_id,
                    chunk_size = uploadJob.chunk_size,
                    full_path = uploadJob.path,
                },
            };
        }

        private void CleanupUploadJob(string task_id)
        {
            if (_jobs.TryRemove(task_id, out PythonUploadState? state))
            {
                state.Dispose();
            }

            messageManager.CompleteJob(task_id);
        }
    }
}
