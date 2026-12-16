using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Linq;
using System.Text.Json;
using tail;

namespace Agent
{
    public class Plugin : IPlugin
    {
        private const int WatchPollIntervalMs = 1000;
        public string Name => "tail";
        private IMessageManager messageManager { get; set; }
        private ITokenManager tokenManager { get; set; }
        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.tokenManager = tokenManager;
        }
        public async Task Execute(ServerJob job)
        {
            TailArgs? args;
            try
            {
                args = JsonSerializer.Deserialize<TailArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.Write(e.ToString(), job.task.id, true, "error");
                return;
            }

            if (args is null)
            {
                messageManager.Write("Invalid parameters", job.task.id, true, "error");
                return;
            }

            if (!args.Validate(out string validationError))
            {
                messageManager.Write(validationError, job.task.id, true, "error");
                return;
            }

            try
            {
                if (args.watch)
                {
                    await Watch(args, job.task.id, job.cancellationtokensource.Token);
                    return;
                }

                Queue<string> lines = ReadTailLines(args.path, args.lines);

                messageManager.AddTaskResponse(new TaskResponse
                {
                    completed = true,
                    user_output = string.Join(Environment.NewLine, lines),
                    task_id = job.task.id,
                });
            }
            catch (Exception e)
            {
                messageManager.Write(e.ToString(), job.task.id, true, "error");
            }
        }

        private static Queue<string> ReadTailLines(string path, int lineCount)
        {
            int capacity = Math.Max(1, lineCount);
            var ringBuffer = new Queue<string>(capacity);

            foreach (string line in File.ReadLines(path))
            {
                if (ringBuffer.Count == capacity)
                {
                    ringBuffer.Dequeue();
                }
                ringBuffer.Enqueue(line);
            }

            return ringBuffer;
        }

        private static Queue<string> ReadTailLines(StreamReader reader, int lineCount)
        {
            int capacity = Math.Max(1, lineCount);
            var ringBuffer = new Queue<string>(capacity);

            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (ringBuffer.Count == capacity)
                {
                    ringBuffer.Dequeue();
                }
                ringBuffer.Enqueue(line);
            }

            return ringBuffer;
        }

        private async Task Watch(TailArgs args, string task_id, CancellationToken token)
        {
            string fullPath = Path.GetFullPath(args.path);
            string directory = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
            string fileName = Path.GetFileName(fullPath);

            using (FileStream fileStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (StreamReader streamReader = new StreamReader(fileStream))
            {
                Queue<string> initialLines = ReadTailLines(streamReader, args.lines);
                string fileContents = string.Join(Environment.NewLine, initialLines);

                // Display existing content of the file
                this.messageManager.Write(fileContents, task_id, false);

                object readLock = new object();
                bool stopped = false;

                // Set up a FileSystemWatcher to monitor the file for changes
                using (FileSystemWatcher watcher = new FileSystemWatcher(directory, fileName))
                {
                    watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size;

                    watcher.Changed += (sender, e) =>
                    {
                        lock (readLock)
                        {
                            if (stopped)
                            {
                                return;
                            }

                            try
                            {
                                string? line;
                                while ((line = streamReader.ReadLine()) is not null)
                                {
                                    this.messageManager.WriteLine(line.Replace(Environment.NewLine, string.Empty), task_id, false);
                                }
                            }
                            catch (Exception ex)
                            {
                                this.messageManager.WriteLine(ex.Message, task_id, false, "error");
                            }
                        }
                    };

                    // Start watching
                    watcher.EnableRaisingEvents = true;

                    try
                    {
                        while (!token.IsCancellationRequested)
                        {
                            await Task.Delay(WatchPollIntervalMs, token);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected when watch is cancelled
                    }
                    finally
                    {
                        watcher.EnableRaisingEvents = false;
                        lock (readLock)
                        {
                            stopped = true;
                        }
                    }
                }
            }

            this.messageManager.WriteLine("Stopped watching file.", task_id, true);
        }
    }

}
