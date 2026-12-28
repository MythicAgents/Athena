using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using tail;

namespace Agent
{
    internal sealed class TailOutput
    {
        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        [JsonPropertyName("lines")]
        public List<string> Lines { get; set; } = new();
    }

    internal sealed class TailLineOutput
    {
        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        [JsonPropertyName("line")]
        public string Line { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(TailOutput))]
    [JsonSerializable(typeof(TailLineOutput))]
    internal partial class TailJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        private const int WatchPollIntervalMs = 1000;
        public string Name => "tail";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public async Task Execute(ServerJob job)
        {
            TailArgs? args;
            try
            {
                args = WireJson.Deserialize<TailArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return;
            }

            if (args is null)
            {
                _messageManager.WriteError(job.task.id, "Invalid parameters", "invalid_arguments");
                return;
            }

            if (!args.Validate(out string validationError))
            {
                string code = validationError.Contains("exist", StringComparison.OrdinalIgnoreCase)
                    ? "not_found"
                    : "invalid_arguments";
                _messageManager.WriteError(job.task.id, validationError, code);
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
                var output = new TailOutput
                {
                    Path = args.path,
                    Lines = lines.ToList(),
                };

                _messageManager.WriteJson(
                    job.task.id,
                    output,
                    TailJsonContext.Default.TailOutput,
                    MessageManagerExtensions.CreateEventMap("fo", args.path));
            }
            catch (Exception e)
            {
                if (args.watch)
                {
                    _messageManager.WriteNdJson(
                        job.task.id,
                        new ErrorOutput { Error = e.Message, Code = "tail_error" },
                        StructuredOutputJsonContext.Default.ErrorOutput,
                        completed: true,
                        status: "error");
                }
                else
                {
                    _messageManager.WriteError(job.task.id, e.Message, "tail_error");
                }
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

        private async Task Watch(TailArgs args, string taskId, CancellationToken token)
        {
            string fullPath = Path.GetFullPath(args.path);
            string directory = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
            string fileName = Path.GetFileName(fullPath);

            using (var fileStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var streamReader = new StreamReader(fileStream))
            {
                Queue<string> initialLines = ReadTailLines(streamReader, args.lines);
                Dictionary<string, string> openEvent = MessageManagerExtensions.CreateEventMap("fo", fullPath);
                if (initialLines.Count == 0)
                {
                    _messageManager.WriteEvent(taskId, "fo", fullPath);
                }
                else
                {
                    bool firstLine = true;
                    foreach (string initialLine in initialLines)
                    {
                        EmitWatchLine(taskId, args.path, initialLine, firstLine ? openEvent : null);
                        firstLine = false;
                    }
                }

                object readLock = new object();
                bool stopped = false;

                using (var watcher = new FileSystemWatcher(directory, fileName))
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
                                    EmitWatchLine(taskId, args.path, line);
                                }
                            }
                            catch (Exception ex)
                            {
                                _messageManager.WriteNdJson(
                                    taskId,
                                    new ErrorOutput { Error = ex.Message, Code = "tail_watch_error" },
                                    StructuredOutputJsonContext.Default.ErrorOutput,
                                    completed: false,
                                    status: "error");
                            }
                        }
                    };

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

            _messageManager.WriteComplete(taskId);
        }

        private void EmitWatchLine(string taskId, string path, string line, Dictionary<string, string>? processResponse = null)
        {
            var record = new TailLineOutput
            {
                Path = path,
                Line = line.Replace("\r", string.Empty).Replace("\n", string.Empty),
            };

            _messageManager.WriteNdJson(taskId, record, TailJsonContext.Default.TailLineOutput, processResponse);
        }
    }
}
