using System.Collections.Concurrent;
using System.Security.Cryptography;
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

        [JsonPropertyName("sha256")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Sha256 { get; set; }

        [JsonPropertyName("uploaded")]
        public bool Uploaded { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(UploadOutput))]
    internal partial class UploadOutputJsonContext : JsonSerializerContext
    {
    }

    internal sealed class UploadJobState : IDisposable
    {
        private bool _disposed;
        public object SyncLock { get; } = new();
        public ServerUploadJob Job { get; }
        public string Host { get; }
        public string TempPath { get; }
        public FileStream? Stream { get; private set; }
        public long BytesWritten { get; set; }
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

        public UploadJobState(ServerUploadJob job, string host)
        {
            Job = job;
            Host = host;
            string directory = Path.GetDirectoryName(job.path) ?? Directory.GetCurrentDirectory();
            TempPath = Path.Combine(directory, $".athena_ul_{Guid.NewGuid():N}.tmp");
        }

        public bool EnsureStreamOpen(out string error)
        {
            error = string.Empty;
            if (Stream is not null)
            {
                return true;
            }

            try
            {
                Stream = new FileStream(TempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        public bool TryFinalizeToDestination(out string error)
        {
            error = string.Empty;
            try
            {
                if (Stream is not null)
                {
                    Stream.Flush(flushToDisk: true);
                    Stream.Dispose();
                    Stream = null;
                }

                File.Move(TempPath, Job.path, overwrite: true);
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                DeleteTempFileBestEffort();
                return false;
            }
        }

        public void AbortAndCleanupTempFile()
        {
            lock (SyncLock)
            {
                CloseAndDeleteTempLocked(deleteTempFile: true);
            }
        }

        public void Dispose(bool deleteTempFile)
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
                CloseAndDeleteTempLocked(deleteTempFile);
            }

            // Dispose outside SyncLock to avoid deadlocking against the cancellation callback.
            registration.Dispose();
        }

        public void Dispose() => Dispose(deleteTempFile: true);

        private void CloseAndDeleteTempLocked(bool deleteTempFile)
        {
            Stream?.Dispose();
            Stream = null;
            if (deleteTempFile)
            {
                DeleteTempFileBestEffort();
            }
        }

        private void DeleteTempFileBestEffort()
        {
            try
            {
                File.Delete(TempPath);
            }
            catch
            {
            }
        }
    }

    public class Plugin : IFilePlugin
    {
        public string Name => "upload";
        private readonly IMessageManager _messageManager;
        private readonly IAgentConfig _config;
        private readonly ConcurrentDictionary<string, UploadJobState> _jobs = new();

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

            if (string.IsNullOrWhiteSpace(args.file))
            {
                _messageManager.WriteError(job.task.id, "Missing file parameter.", "invalid_arguments");
                return Task.CompletedTask;
            }

            int effectiveChunkSize = args.chunk_size > 0 ? args.chunk_size : _config.chunk_size;
            var uploadJob = new ServerUploadJob(job, effectiveChunkSize)
            {
                path = args.path,
                file_id = args.file,
                task = job.task,
                chunk_num = 1,
            };

            var state = new UploadJobState(uploadJob, args.host);
            if (!_jobs.TryAdd(job.task.id, state))
            {
                state.Dispose(deleteTempFile: true);
                _messageManager.WriteError(job.task.id, "Failed to add job to tracker", "upload_error");
                return Task.CompletedTask;
            }

            // Close and remove any staged temp file immediately when cancelled.
            state.SetCancelRegistration(uploadJob.cancellationtokensource.Token.Register(state.AbortAndCleanupTempFile));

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
            if (!_jobs.TryGetValue(response.task_id, out UploadJobState? state))
            {
                _messageManager.WriteError(response.task_id, "Failed to get job", "not_found");
                return Task.CompletedTask;
            }

            bool shouldCompleteJob;
            bool deleteTempFile;
            UploadTaskResponse? uploadResponse;

            lock (state.SyncLock)
            {
                (uploadResponse, shouldCompleteJob, deleteTempFile) = ProcessNextMessageLocked(state, response);
            }

            if (shouldCompleteJob)
            {
                CompleteUploadJob(response.task_id, deleteTempFile);
            }

            if (uploadResponse is not null)
            {
                _messageManager.AddTaskResponse(uploadResponse);
            }

            return Task.CompletedTask;
        }

        private (UploadTaskResponse? Response, bool CompleteJob, bool DeleteTempFile) ProcessNextMessageLocked(
            UploadJobState state,
            ServerTaskingResponse response)
        {
            ServerUploadJob uploadJob = state.Job;

            if (uploadJob.cancellationtokensource.IsCancellationRequested)
            {
                _messageManager.WriteError(response.task_id, "Cancellation Requested", "cancelled");
                return (null, true, true);
            }

            int totalChunks = uploadJob.total_chunks;
            UploadChunkValidation validation = FileTransferHelper.ValidateUploadChunk(
                response,
                uploadJob.chunk_num,
                ref totalChunks);
            uploadJob.total_chunks = totalChunks;

            if (validation.Status == UploadChunkStatus.Duplicate)
            {
                return (BuildNextChunkRequest(response.task_id, uploadJob), false, true);
            }

            if (validation.Status == UploadChunkStatus.Error)
            {
                _messageManager.WriteError(response.task_id, validation.ErrorMessage, validation.ErrorCode);
                return (null, true, true);
            }

            if (!TryWriteChunkLocked(state, validation.Bytes, out string writeError))
            {
                _messageManager.WriteError(response.task_id, writeError, "upload_error");
                return (null, true, true);
            }

            state.BytesWritten += validation.Bytes.Length;
            state.Hasher.AppendData(validation.Bytes);

            int completedChunk = uploadJob.chunk_num;
            uploadJob.chunk_num++;

            if (completedChunk < uploadJob.total_chunks)
            {
                return (BuildNextChunkRequest(response.task_id, uploadJob), false, true);
            }

            if (!state.TryFinalizeToDestination(out string finalizeError))
            {
                _messageManager.WriteError(response.task_id, finalizeError, "upload_error");
                return (null, true, true);
            }

            string sha256 = Convert.ToHexString(state.Hasher.GetHashAndReset()).ToLowerInvariant();
            string completionJson = JsonSerializer.Serialize(
                new UploadOutput
                {
                    Path = uploadJob.path,
                    Host = state.Host,
                    FileId = uploadJob.file_id ?? string.Empty,
                    BytesWritten = state.BytesWritten,
                    Sha256 = sha256,
                    Uploaded = true,
                },
                UploadOutputJsonContext.Default.UploadOutput);

            var completionResponse = new UploadTaskResponse
            {
                task_id = response.task_id,
                user_output = completionJson,
                upload = new UploadTaskResponseData
                {
                    file_id = uploadJob.file_id,
                    full_path = uploadJob.path,
                },
                completed = true,
                process_response = MessageManagerExtensions.CreateEventMap("fw", uploadJob.path, state.Host),
            };

            return (completionResponse, true, false);
        }

        private static UploadTaskResponse BuildNextChunkRequest(string taskId, ServerUploadJob uploadJob)
        {
            return new UploadTaskResponse
            {
                task_id = taskId,
                status = FileTransferHelper.FormatProgressBar(uploadJob.chunk_num - 1, uploadJob.total_chunks),
                upload = new UploadTaskResponseData
                {
                    chunk_num = uploadJob.chunk_num,
                    file_id = uploadJob.file_id,
                    chunk_size = uploadJob.chunk_size,
                    full_path = uploadJob.path,
                },
            };
        }

        private static bool TryWriteChunkLocked(UploadJobState state, byte[] bytes, out string error)
        {
            if (!state.EnsureStreamOpen(out error))
            {
                return false;
            }

            try
            {
                state.Stream!.Write(bytes, 0, bytes.Length);
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        private void CompleteUploadJob(string task_id, bool deleteTempFile)
        {
            if (_jobs.TryRemove(task_id, out UploadJobState? state))
            {
                state.Dispose(deleteTempFile);
            }

            _messageManager.CompleteJob(task_id);
        }
    }
}
