using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Collections.Concurrent;
using System.Text.Json;
using upload;

namespace Agent
{
    public class Plugin : IFilePlugin
    {
        public string Name => "upload";
        private const int StatusBarWidth = 50;
        private IMessageManager messageManager { get; set; }
        private IAgentConfig config { get; set; }
        private ConcurrentDictionary<string, ServerUploadJob> uploadJobs { get; set; }
        private ConcurrentDictionary<string, FileStream> _streams { get; set; }
        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.uploadJobs = new ConcurrentDictionary<string, ServerUploadJob>();
            this._streams = new ConcurrentDictionary<string, FileStream>();
            this.config = config;
        }

        public async Task Execute(ServerJob job)
        {
            UploadArgs? args;
            try
            {
                args = JsonSerializer.Deserialize<UploadArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    user_output = e.Message,
                    completed = true,
                    task_id = job.task.id
                }.ToJson());
                return;
            }

            string message = string.Empty;
            if (args is null || !args.Validate(out message))
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    user_output = string.IsNullOrEmpty(message) ? "Invalid parameters" : message,
                    completed = true,
                    task_id = job.task.id
                }.ToJson());
                return;
            }

            //Create our upload job object
            ServerUploadJob uploadJob = new ServerUploadJob(job, this.config.chunk_size)
            {
                path = args.path,
                file_id = args.file,
                task = job.task,
                chunk_num = 1,
            };

            //Add job to our tracker
            if (!uploadJobs.TryAdd(job.task.id, uploadJob))
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    user_output = "failed to add job to tracker",
                    completed = true,
                    task_id = job.task.id
                }.ToJson());
                return;
            }

            //Create the file stream for the upload
            try
            {
                FileStream stream = new FileStream(uploadJob.path, FileMode.Create, FileAccess.Write);
                if (!_streams.TryAdd(job.task.id, stream))
                {
                    stream.Dispose();
                    messageManager.AddTaskResponse(new TaskResponse
                    {
                        status = "error",
                        completed = true,
                        task_id = job.task.id,
                        user_output = "Failed to register upload stream.",
                    }.ToJson());
                    this.CompleteUploadJob(job.task.id);
                    return;
                }
            }
            catch (Exception e)
            {
                //Something went wrong and we can't upload here, inform the user
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    completed = true,
                    task_id = job.task.id,
                    user_output = e.ToString(),
                }.ToJson());
                this.CompleteUploadJob(job.task.id);
                return;
            }

            //Officially kick off file upload with Mythic
            messageManager.AddTaskResponse(new UploadTaskResponse
            {
                task_id = job.task.id,
                upload = new UploadTaskResponseData
                {
                    chunk_size = uploadJob.chunk_size,
                    chunk_num = uploadJob.chunk_num,
                    file_id = uploadJob.file_id,
                    full_path = uploadJob.path,
                }
            }.ToJson());
        }

        public async Task HandleNextMessage(ServerTaskingResponse response)
        {
            ServerUploadJob? uploadJob = this.GetJob(response.task_id);

            //Did we get an upload job
            if (uploadJob is null)
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    completed = true,
                    task_id = response.task_id,
                    user_output = "Failed to get job",
                }.ToJson());
                return;
            }

            //Did user request cancellation of the job?
            if (uploadJob.cancellationtokensource.IsCancellationRequested)
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    completed = true,
                    task_id = response.task_id,
                    user_output = "Cancellation Requested",
                }.ToJson());
                this.CompleteUploadJob(response.task_id);
                return;
            }

            //Update the chunks required for the upload
            if (uploadJob.total_chunks == 0)
            {
                if (response.total_chunks == 0)
                {
                    messageManager.AddTaskResponse(new TaskResponse
                    {
                        status = "error",
                        completed = true,
                        task_id = response.task_id,
                        user_output = "Failed to get number of chunks",
                    }.ToJson());
                    this.CompleteUploadJob(response.task_id);
                    return;
                }

                uploadJob.total_chunks = response.total_chunks; //Set the number of chunks provided to us from the server
            }

            //Did we get chunk data?
            if (string.IsNullOrEmpty(response.chunk_data)) //Handle our current chunk
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    completed = true,
                    task_id = response.task_id,
                    user_output = "chunk data was empty.",
                }.ToJson());
                this.CompleteUploadJob(response.task_id);
                return;
            }

            byte[] chunkBytes;
            try
            {
                chunkBytes = Misc.Base64DecodeToByteArray(response.chunk_data);
            }
            catch (Exception e)
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    completed = true,
                    task_id = response.task_id,
                    user_output = $"Failed to decode chunk data: {e.Message}",
                }.ToJson());
                this.CompleteUploadJob(response.task_id);
                return;
            }

            //Write the chunk data to our stream
            if (!this.HandleNextChunk(chunkBytes, response.task_id))
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    completed = true,
                    task_id = response.task_id,
                    user_output = "Failed to process message.",
                }.ToJson());
                this.CompleteUploadJob(response.task_id);
                return;
            }

            //Increment chunk number for tracking
            uploadJob.chunk_num++;

            //Prepare response to Mythic
            UploadTaskResponse ur = new UploadTaskResponse()
            {
                task_id = response.task_id,
                status = $"{GetStatusBar(uploadJob.chunk_num,uploadJob.total_chunks)}",
                upload = new UploadTaskResponseData
                {
                    chunk_num = uploadJob.chunk_num,
                    file_id = uploadJob.file_id,
                    chunk_size = uploadJob.chunk_size,
                    full_path = uploadJob.path
                }
            };

            //Check if we're done
            if (response.chunk_num == uploadJob.total_chunks)
            {
                ur = new UploadTaskResponse()
                {
                    task_id = response.task_id,
                    upload = new UploadTaskResponseData
                    {
                        file_id = uploadJob.file_id,
                        full_path = uploadJob.path,
                    },
                    completed = true
                };
                this.CompleteUploadJob(response.task_id);
            }

            //Return response
            messageManager.AddTaskResponse(ur.ToJson());
        }

        /// <summary>
        /// Complete and remove the upload job from our tracker
        /// </summary>
        /// <param name="task_id">The task ID of the upload job to complete</param>
        private void CompleteUploadJob(string task_id)
        {
            uploadJobs.TryRemove(task_id, out _);

            if (_streams.TryRemove(task_id, out var stream) && stream is not null)
            {
                stream.Dispose();
            }

            this.messageManager.CompleteJob(task_id);
        }

        /// <summary>
        /// Write the next chunk to the file
        /// </summary>
        /// <param name="bytes">Decoded chunk bytes</param>
        /// <param name="job_id">Task ID of the upload job</param>
        private bool HandleNextChunk(byte[] bytes, string job_id)
        {
            if (!_streams.TryGetValue(job_id, out var stream) || stream is null)
            {
                this.messageManager.WriteLine("No stream available.", job_id, true, "error");
                return false;
            }

            try
            {
                stream.Write(bytes, 0, bytes.Length);
                return true;
            }
            catch (Exception e)
            {
                this.messageManager.WriteLine(e.ToString(), job_id, true, "error");
                return false;
            }
        }
        /// <summary>
        /// Get an upload job by ID
        /// </summary>
        /// <param name="task_id">ID of the upload job</param>
        private ServerUploadJob? GetJob(string task_id)
        {
            return uploadJobs.TryGetValue(task_id, out var job) ? job : null;
        }
        string GetStatusBar(int chunk_num, int total_chunks)
        {
            double progress = total_chunks > 0 ? Math.Clamp((double)(chunk_num - 1) / total_chunks, 0.0, 1.0) : 0.0;
            int filledBars = (int)(progress * StatusBarWidth);
            int emptyBars = StatusBarWidth - filledBars;
            string bar = new string('#', filledBars) + new string('-', emptyBars);
            return $"[{bar}] {progress:P0}"; // \r overwrites the current line
        }
    }
}
