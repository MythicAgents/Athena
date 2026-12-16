using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    public class DownloadJsonResponse
    {
        public int currentChunk { get; set; }
        public int totalChunks { get; set; }
        public string file_id { get; set; } = string.Empty;

        public string ToJson()
        {
            return JsonSerializer.Serialize(this);
        }
    }
    public class Plugin : IFilePlugin
    {
        private const long MaxInMemoryZipBytes = 1073741824;
        public string Name => "zip-dl";
        private IMessageManager messageManager { get; set; }
        private IAgentConfig agentConfig { get; set; }
        private ConcurrentDictionary<string, Stream> _streams = new ConcurrentDictionary<string, Stream>();
        private ConcurrentDictionary<string, ServerDownloadJob> downloadJobs { get; set; }
        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.agentConfig = config;
            this.downloadJobs = new();
        }
        long GetFolderSize(DirectoryInfo directoryInfo)
        {
            long totalSize = 0;

            // Get the size of all files in this directory and subdirectories
            FileInfo[] files = directoryInfo.GetFiles("*", SearchOption.AllDirectories);

            foreach (FileInfo file in files)
            {
                totalSize += file.Length;
            }

            return totalSize;
        }

        void DebugWriteLine(string message, string task_id)
        {
            if (agentConfig.debug)
            {
                messageManager.WriteLine(message,task_id,false);
            }
        }

        public async Task Execute(ServerJob job)
        {
            Stream? createdStream = null;
            try
            {
                ZipDlArgs? args = JsonSerializer.Deserialize<ZipDlArgs>(job.task.parameters);
                if (args is null || string.IsNullOrEmpty(args.source))
                {
                    messageManager.AddTaskResponse(new TaskResponse()
                    {
                        task_id = job.task.id,
                        user_output = "Invalid parameters.",
                        completed = true,
                        status = "error"
                    });
                    return;
                }

                if (!string.IsNullOrEmpty(args.destination))
                {
                    args.write = true;
                }

                if (!args.Validate())
                {
                    messageManager.AddTaskResponse(new TaskResponse()
                    {
                        task_id = job.task.id,
                        user_output = "Destination path is required when write=true.",
                        completed = true,
                        status = "error"
                    });
                    return;
                }

                var dirInfo = new DirectoryInfo(args.source);

                if (!dirInfo.Exists)
                {
                    messageManager.AddTaskResponse(new TaskResponse()
                    {
                        task_id = job.task.id,
                        user_output = "Directory doesn't exist.",
                        completed = true,
                        status = "error"
                    });
                    return;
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
                        messageManager.AddTaskResponse(new TaskResponse()
                        {
                            task_id = job.task.id,
                            user_output = $"This zip is gonna be pretty big, the folder is ({directorySize}) bytes, consider specifying write=true to flush to disk first, or specify force=true to specify force it to be in memory",
                            completed = true,
                            status = "error"
                        });
                        return;
                    }

                    MemoryStream memStream = new MemoryStream();
                    createdStream = memStream;
                    ZipFile.CreateFromDirectory(args.source, memStream, CompressionLevel.SmallestSize, false);
                }

                if (!_streams.TryAdd(job.task.id, createdStream))
                {
                    createdStream.Dispose();
                    createdStream = null;
                    messageManager.AddTaskResponse(new TaskResponse()
                    {
                        task_id = job.task.id,
                        user_output = "Failed to register download stream.",
                        completed = true,
                        status = "error"
                    });
                    return;
                }

                long streamLength = createdStream.Length;
                createdStream = null; // Ownership transferred to _streams
                await StartSendFile(job, agentConfig.chunk_size, streamLength, dirInfo.Name);
            }
            catch (Exception e)
            {
                createdStream?.Dispose();
                messageManager.AddTaskResponse(new TaskResponse()
                {
                    task_id = job.task.id,
                    user_output = e.ToString(),
                    completed = true,
                    status = "error"
                });
                CompleteDownloadJob(job.task.id);
            }
        }
        private async Task StartSendFile(ServerJob server_job, int chunk_size, long stream_size, string file_name)
        {
            ServerDownloadJob job = new ServerDownloadJob(server_job, "", chunk_size);

            job.total_chunks = GetTotalChunks(stream_size, chunk_size);
            if (job.total_chunks <= 0)
            {
                messageManager.AddTaskResponse(new TaskResponse()
                {
                    task_id = job.task.id,
                    user_output = "Failed calculating number of chunks.",
                    completed = true,
                    status = "error"
                });
                CompleteDownloadJob(job.task.id);
                return;
            }

            job.path = $"{file_name}.zip";
            downloadJobs.GetOrAdd(job.task.id, job);


            messageManager.AddTaskResponse(new DownloadTaskResponse
            {
                user_output = string.Empty,
                download = new DownloadTaskResponseData()
                {
                    total_chunks = job.total_chunks,
                    full_path = job.path,
                    chunk_num = 0,
                    chunk_data = string.Empty,
                    is_screenshot = false,
                    host = Environment.MachineName,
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
                    host = string.Empty,
                    file_id = downloadJob.file_id,
                    full_path = downloadJob.path,
                    chunk_num = downloadJob.chunk_num,
                },
                status = isCompleted ? string.Empty : $"Processed {downloadJob.chunk_num}/{downloadJob.total_chunks}",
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
        private int GetTotalChunks(long size, int chunk_size)
        {
            if (chunk_size <= 0)
            {
                return 0;
            }

            try
            {
                return (int)Math.Ceiling((double)size / chunk_size);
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
                chunk = e.ToString();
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
    }
}
