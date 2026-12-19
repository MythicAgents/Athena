using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Security.Principal;
using System.Globalization;
using System.Security.Cryptography;
using System.IO;

namespace Agent
{
    public class DownloadJsonResponse
    {
        public int currentChunk { get; set; }
        public int totalChunks { get; set; }
        public string file_id { get; set; } = string.Empty;

        public string ToJson()
        {
            return WireJson.Serialize(this);
        }
    }
    public class Plugin : IFilePlugin
    {
        public string Name => "download";
        private const int StatusBarWidth = 50;
        private IMessageManager messageManager { get; set; }
        private ILogger logger { get; set; }
        private ITokenManager tokenManager { get; set; }
        private IAgentConfig config { get; set; }
        private ConcurrentDictionary<string, ServerDownloadJob> downloadJobs { get; set; }
        private ConcurrentDictionary<string, FileStream> _streams { get; set; }
        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.logger = logger;
            this.downloadJobs = new ConcurrentDictionary<string, ServerDownloadJob>();
            this._streams = new ConcurrentDictionary<string, FileStream>();
            this.tokenManager = tokenManager;
            this.config = config;
        }

        public async Task Execute(ServerJob job)
        {
            DownloadArgs? args;
            try
            {
                args = WireJson.Deserialize<DownloadArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.AddTaskResponse(new DownloadTaskResponse
                {
                    status = "error",
                    user_output = e.Message,
                    completed = true,
                    task_id = job.task.id
                }.ToJson());
                return;
            }

            string message = string.Empty;

            //Validate params
            if (args is null || !args.Validate(out message))
            {
                messageManager.AddTaskResponse(new DownloadTaskResponse
                {
                    status = "error",
                    user_output = string.IsNullOrEmpty(message) ? "Invalid parameters" : message,
                    completed = true,
                    task_id = job.task.id
                }.ToJson());
                return;
            }

            //Create our download job object
            ServerDownloadJob downloadJob = new ServerDownloadJob(job, args.path, this.config.chunk_size)
            {
                host = PathHelper.IsRemoteWindowsHost(args.host)
                    ? args.host.Trim().TrimStart('\\')
                    : (string.IsNullOrWhiteSpace(args.host) ? System.Net.Dns.GetHostName() : args.host.Trim()),
            };

            //Figure out the total number of chunks required
            downloadJob.total_chunks = GetTotalChunks(downloadJob);

            //Something went wrong
            if (downloadJob.total_chunks <= 0)
            {
                messageManager.AddTaskResponse(new DownloadTaskResponse
                {
                    status = "error",
                    user_output = "Failed calculating number of messages",
                    completed = true,
                    task_id = job.task.id
                }.ToJson());
                this.CompleteDownloadJob(job.task.id);
                return;
            }

            //Add our file stream to the tracker
            try
            {
                FileStream stream = new FileStream(downloadJob.path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (!_streams.TryAdd(job.task.id, stream))
                {
                    stream.Dispose();
                    messageManager.AddTaskResponse(new DownloadTaskResponse
                    {
                        status = "error",
                        user_output = "Failed to register download stream.",
                        completed = true,
                        task_id = job.task.id
                    }.ToJson());
                    this.CompleteDownloadJob(job.task.id);
                    return;
                }
            }
            catch (Exception e)
            {
                messageManager.AddTaskResponse(new DownloadTaskResponse
                {
                    status = "error",
                    user_output = e.ToString(),
                    completed = true,
                    task_id = job.task.id
                }.ToJson());
                this.CompleteDownloadJob(job.task.id);
                return;
            }

            //Add the job to the list of jobs
            downloadJobs.GetOrAdd(job.task.id, downloadJob);

            //Send the first response, start download process.
            messageManager.AddTaskResponse(new DownloadTaskResponse
            {
                user_output = new DownloadJsonResponse()
                {
                    currentChunk = 0,
                    totalChunks = downloadJob.total_chunks,
                    file_id = string.Empty,
                }.ToJson(),
                download = new DownloadTaskResponseData()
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
            }.ToJson());
        }

        public async Task HandleNextMessage(ServerTaskingResponse response)
        {
            // Get the associated download job
            ServerDownloadJob? downloadJob = GetJob(response.task_id);
            if (downloadJob is null)
            {
                messageManager.WriteLine("Failed to get download job.", response.task_id, true, "error");
                return;
            }

            // Handle cancellation or server error
            if (response.status != "success" || downloadJob.cancellationtokensource.IsCancellationRequested)
            {
                string message = response.status != "success"
                    ? "An error occurred while communicating with the server."
                    : "Cancelled by user.";
                messageManager.WriteLine(message, response.task_id, true, "error");
                CompleteDownloadJob(response.task_id);
                return;
            }

            // Initialize file ID if not already set
            if (string.IsNullOrEmpty(downloadJob.file_id))
            {
                downloadJob.file_id = response.file_id;
            }

            // Increment the chunk number
            downloadJob.chunk_num++;

            // Check if the job is completed
            bool isCompleted = downloadJob.chunk_num == downloadJob.total_chunks;

            // Prepare the download response
            var downloadResponse = new DownloadTaskResponse
            {
                task_id = response.task_id,
                user_output = new DownloadJsonResponse
                {
                    currentChunk = downloadJob.chunk_num,
                    totalChunks = downloadJob.total_chunks,
                    file_id = downloadJob.file_id,
                }.ToJson(),
                download = new DownloadTaskResponseData
                {
                    is_screenshot = false,
                    host = downloadJob.host,
                    file_id = downloadJob.file_id,
                    full_path = downloadJob.path,
                    chunk_num = downloadJob.chunk_num,
                },
                //status = isCompleted ? string.Empty : $"Processed {downloadJob.chunk_num}/{downloadJob.total_chunks}",
                status = isCompleted ? string.Empty : GetStatusBar(downloadJob.chunk_num, downloadJob.total_chunks),
                completed = isCompleted,
            };

            // Handle the next chunk
            if (TryHandleNextChunk(downloadJob, out var chunk))
            {
                downloadResponse.download.chunk_data = chunk;
            }
            else
            {
                downloadResponse.user_output = chunk; // This holds the error message
                downloadResponse.status = "error";
                downloadResponse.download.chunk_data = string.Empty;
                downloadResponse.completed = true;
            }

            // Add the response to the message manager
            messageManager.AddTaskResponse(downloadResponse.ToJson());

            // Complete the job if finished
            if (downloadResponse.completed)
            {
                CompleteDownloadJob(response.task_id);
            }
        }

        /// <summary>
        /// Return the number of chunks required to download the file
        /// </summary>
        /// <param name="job">Download job that's being tracked</param>
        private int GetTotalChunks(ServerDownloadJob job)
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
        /// <summary>
        /// Complete and remove the download job from our tracker
        /// </summary>
        /// <param name="task_id">The task ID of the download job to complete</param>
        public void CompleteDownloadJob(string task_id)
        {
            downloadJobs.TryRemove(task_id, out _);

            if (_streams.TryRemove(task_id, out var stream) && stream is not null)
            {
                stream.Dispose();
            }
            this.messageManager.CompleteJob(task_id);
        }
        /// <summary>
        /// Read the next chunk from the file
        /// </summary>
        /// <param name="job">Download job that's being tracked</param>
        public bool TryHandleNextChunk(ServerDownloadJob job, out string chunk)
        {
            chunk = string.Empty;

            if (!_streams.TryGetValue(job.task.id, out var stream) || stream is null)
            {
                chunk = "No stream available.";
                return false;
            }

            try
            {
                long streamLength = stream.Length;
                long totalBytesRead = (long)job.chunk_size * (job.chunk_num - 1);
                long remainingBytes = streamLength - totalBytesRead;

                // Determine the buffer size based on remaining bytes.
                int bufferSize = (int)Math.Min(job.chunk_size, remainingBytes);
                if (bufferSize <= 0)
                {
                    job.complete = true;
                    return false;
                }

                byte[] buffer = new byte[bufferSize];

                // Seek and read from the stream.
                stream.Seek(job.bytesRead, SeekOrigin.Begin);
                int bytesRead = stream.Read(buffer, 0, bufferSize);
                job.bytesRead += bytesRead;

                // Encode the chunk to Base64.
                chunk = Convert.ToBase64String(buffer, 0, bytesRead);

                // Mark job as complete if all bytes are read.
                if (job.bytesRead >= streamLength)
                {
                    job.complete = true;
                }

                return true;
            }
            catch (Exception e)
            {
                // Handle exceptions gracefully.
                job.complete = true;
                chunk = $"Error: {e.Message}";
                return false;
            }
        }

        /// <summary>
        /// Get a download job by ID
        /// </summary>
        /// <param name="task_id">ID of the download job</param>
        public ServerDownloadJob? GetJob(string task_id)
        {
            return downloadJobs.TryGetValue(task_id, out var job) ? job : null;
        }
        string GetStatusBar(int chunk_num, int total_chunks)
        {
            double progress = total_chunks > 0 ? Math.Clamp((double)chunk_num / total_chunks, 0.0, 1.0) : 0.0;
            int filledBars = (int)(progress * StatusBarWidth);
            int emptyBars = StatusBarWidth - filledBars;

            string bar = new string('#', filledBars) + new string('-', emptyBars);
            return $"[{bar}] {progress:P0}"; // \r overwrites the current line
        }
    }
}