using Agent.Interfaces;
using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Agent.Models;
using http_server;
using System.Net;
using Agent.Utilities;
using System.Text;

namespace http_server
{
    internal interface IHttpServerListener : IDisposable
    {
        bool IsListening { get; }
        void AddPrefix(string uriPrefix);
        void Start();
        void Stop();
        Task<HttpListenerContext> GetContextAsync();
    }

    internal sealed class SystemHttpServerListener : IHttpServerListener
    {
        private readonly HttpListener _listener = new();

        public bool IsListening => _listener.IsListening;
        public void AddPrefix(string uriPrefix) => _listener.Prefixes.Add(uriPrefix);
        public void Start() => _listener.Start();
        public void Stop() => _listener.Stop();
        public Task<HttpListenerContext> GetContextAsync() => _listener.GetContextAsync();
        public void Dispose() => ((IDisposable)_listener).Dispose();
    }
}

namespace Agent
{
    internal sealed class HttpServerEventOutput
    {
        [JsonPropertyName("event")]
        public string Event { get; set; } = string.Empty;

        [JsonPropertyName("port")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Port { get; set; }

        [JsonPropertyName("timestamp")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Timestamp { get; set; }

        [JsonPropertyName("method")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Method { get; set; }

        [JsonPropertyName("path")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Path { get; set; }

        [JsonPropertyName("remote_ip")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? RemoteIp { get; set; }

        [JsonPropertyName("status_code")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? StatusCode { get; set; }

        [JsonPropertyName("body")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Body { get; set; }

        [JsonPropertyName("error")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Error { get; set; }
    }

    internal sealed class HttpServerActionOutput
    {
        [JsonPropertyName("action")]
        public string Action { get; set; } = string.Empty;

        [JsonPropertyName("path")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Path { get; set; }

        [JsonPropertyName("file_name")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? FileName { get; set; }

        [JsonPropertyName("size")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Size { get; set; }

        [JsonPropertyName("hosted")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Hosted { get; set; }

        [JsonPropertyName("stopped")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Stopped { get; set; }
    }

    internal sealed class HttpServerHostedFileOutput
    {
        [JsonPropertyName("file_name")]
        public string FileName { get; set; } = string.Empty;

        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        [JsonPropertyName("size")]
        public int Size { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(HttpServerEventOutput))]
    [JsonSerializable(typeof(HttpServerActionOutput))]
    [JsonSerializable(typeof(List<HttpServerHostedFileOutput>))]
    internal partial class HttpServerJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "http-server";
        private readonly Func<IHttpServerListener> _listenerFactory;
        private IMessageManager messageManager { get; set; }
        private ConcurrentDictionary<string, byte[]> availableFiles;
        private string start_task = String.Empty;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
            : this(messageManager, () => new SystemHttpServerListener())
        {
        }

        internal Plugin(IMessageManager messageManager, Func<IHttpServerListener> listenerFactory)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(listenerFactory);
            this.messageManager = messageManager;
            this._listenerFactory = listenerFactory;
            this.availableFiles = new ConcurrentDictionary<string, byte[]>();
        }

        public async Task Execute(ServerJob job)
        {
            HttpServerArgs? args;
            try
            {
                args = WireJson.Deserialize<HttpServerArgs>(job.task.parameters);
            }
            catch (Exception ex)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse parameters: {ex.Message}", "invalid_parameters");
                return;
            }

            if (args is null || !args.Validate())
            {
                messageManager.WriteError(job.task.id, "Failed to validate params", "invalid_parameters");
                return;
            }

            switch (args.action.ToLowerInvariant())
            {
                case "start":
                    await Start(args.port, job.cancellationtokensource, job.task.id, false);
                    break;
                case "host":
                    await AddFile(args.fileName, args.fileContents, job.task.id);
                    break;
                case "stop":
                    await Stop(job.task.id);
                    break;
                case "list":
                    ListFiles(job.task.id);
                    break;
                default:
                    messageManager.WriteError(job.task.id, $"Unknown action: {args.action}", "invalid_action");
                    break;
            }
        }

        private void ListFiles(string taskId)
        {
            List<HttpServerHostedFileOutput> entries = availableFiles
                .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kvp => new HttpServerHostedFileOutput
                {
                    FileName = kvp.Key,
                    Path = $"/{kvp.Key.TrimStart('/')}",
                    Size = kvp.Value?.Length ?? 0,
                })
                .ToList();

            messageManager.WriteJson(taskId, entries, HttpServerJsonContext.Default.ListHttpServerHostedFileOutput);
        }

        private async Task Start(int port, CancellationTokenSource cts, string task_id, bool ssl)
        {
            if (Interlocked.CompareExchange(ref start_task, task_id, string.Empty) != string.Empty)
            {
                messageManager.WriteError(task_id, "HTTP server is already running.", "already_running");
                return;
            }

            bool started = false;
            try
            {
                availableFiles = new ConcurrentDictionary<string, byte[]>();
                using (IHttpServerListener listener = _listenerFactory())
                {
                    listener.AddPrefix($"http://localhost:{port}/");
                    if (ssl)
                    {
                        listener.AddPrefix($"https://localhost:{port}/");
                    }

                    try
                    {
                        listener.Start();
                    }
                    catch (Exception e)
                    {
                        messageManager.WriteError(task_id, e.Message, "http_server_start_error");
                        return;
                    }

                    started = true;
                    using var reg = cts.Token.Register(() =>
                    {
                        try
                        {
                            listener.Stop();
                        }
                        catch
                        {
                        }
                    });

                    messageManager.WriteNdJson(
                        task_id,
                        new HttpServerEventOutput
                        {
                            Event = "started",
                            Port = port,
                            Timestamp = DateTime.UtcNow.ToString("O"),
                        },
                        HttpServerJsonContext.Default.HttpServerEventOutput,
                        MessageManagerExtensions.CreateEventMap("nl", $"HTTP server listening on port {port}"));

                    while (!cts.IsCancellationRequested)
                    {
                        try
                        {
                            HttpListenerContext context = await listener.GetContextAsync();
                            _ = HandleRequestAsync(context, task_id);
                        }
                        catch (Exception ex) when (!cts.IsCancellationRequested)
                        {
                            messageManager.WriteNdJson(
                                task_id,
                                new HttpServerEventOutput
                                {
                                    Event = "error",
                                    Port = port,
                                    Timestamp = DateTime.UtcNow.ToString("O"),
                                    Error = ex.Message,
                                },
                                HttpServerJsonContext.Default.HttpServerEventOutput);

                            if (!listener.IsListening || ex is ObjectDisposedException)
                            {
                                break;
                            }
                        }
                        catch (Exception)
                        {
                            break;
                        }
                    }
                }
            }
            finally
            {
                Interlocked.CompareExchange(ref start_task, string.Empty, task_id);
                if (started)
                {
                    messageManager.WriteNdJson(
                        task_id,
                        new HttpServerEventOutput
                        {
                            Event = "stopped",
                            Port = port,
                            Timestamp = DateTime.UtcNow.ToString("O"),
                        },
                        HttpServerJsonContext.Default.HttpServerEventOutput);
                    messageManager.WriteComplete(task_id);
                }
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext context, string taskId)
        {
            if (context is null || context.Request is null || context.Request.Url is null)
            {
                return;
            }

            string timestamp = DateTime.UtcNow.ToString("O");
            string method = context.Request.HttpMethod ?? string.Empty;
            string localPath = context.Request.Url.LocalPath ?? "/";
            string remoteIp = context.Request.RemoteEndPoint?.ToString() ?? string.Empty;
            string requestUrl = localPath.TrimStart('/');

            try
            {
                if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    string responseContent = "{}";
                    context.Response.StatusCode = (int)HttpStatusCode.OK;
                    byte[] responseBytes = Encoding.ASCII.GetBytes(responseContent);
                    await context.Response.OutputStream.WriteAsync(responseBytes, 0, responseBytes.Length);

                    string? postBody = null;
                    if (context.Request.ContentLength64 > 0)
                    {
                        using var stream = new MemoryStream();
                        await context.Request.InputStream.CopyToAsync(stream);
                        postBody = Encoding.UTF8.GetString(stream.ToArray());
                    }

                    messageManager.WriteNdJson(
                        taskId,
                        new HttpServerEventOutput
                        {
                            Event = "request",
                            Timestamp = timestamp,
                            Method = method,
                            Path = localPath,
                            RemoteIp = remoteIp,
                            StatusCode = (int)HttpStatusCode.OK,
                            Body = postBody,
                        },
                        HttpServerJsonContext.Default.HttpServerEventOutput);
                    return;
                }

                if (!availableFiles.TryGetValue(requestUrl, out byte[]? fileContent))
                {
                    context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                    messageManager.WriteNdJson(
                        taskId,
                        new HttpServerEventOutput
                        {
                            Event = "request",
                            Timestamp = timestamp,
                            Method = method,
                            Path = localPath,
                            RemoteIp = remoteIp,
                            StatusCode = (int)HttpStatusCode.NotFound,
                        },
                        HttpServerJsonContext.Default.HttpServerEventOutput);
                    return;
                }

                context.Response.StatusCode = (int)HttpStatusCode.OK;
                context.Response.ContentType = "application/octet-stream";
                context.Response.ContentLength64 = fileContent.Length;

                await context.Response.OutputStream.WriteAsync(fileContent, 0, fileContent.Length);
                messageManager.WriteNdJson(
                    taskId,
                    new HttpServerEventOutput
                    {
                        Event = "request",
                        Timestamp = timestamp,
                        Method = method,
                        Path = localPath,
                        RemoteIp = remoteIp,
                        StatusCode = (int)HttpStatusCode.OK,
                    },
                    HttpServerJsonContext.Default.HttpServerEventOutput);
            }
            catch (Exception ex)
            {
                messageManager.WriteNdJson(
                    taskId,
                    new HttpServerEventOutput
                    {
                        Event = "error",
                        Timestamp = timestamp,
                        Method = method,
                        Path = localPath,
                        RemoteIp = remoteIp,
                        Error = ex.Message,
                    },
                    HttpServerJsonContext.Default.HttpServerEventOutput);
            }
            finally
            {
                try
                {
                    context.Response.Close();
                }
                catch
                {
                }
            }
        }

        private Task AddFile(string fileName, string fileContents, string task_id)
        {
            try
            {
                byte[] fileContent = Convert.FromBase64String(fileContents);
                availableFiles[fileName] = fileContent;
                string hostedPath = $"/{fileName.TrimStart('/')}";
                messageManager.WriteJson(
                    task_id,
                    new HttpServerActionOutput
                    {
                        Action = "host",
                        FileName = fileName,
                        Path = hostedPath,
                        Size = fileContent.Length,
                        Hosted = true,
                    },
                    HttpServerJsonContext.Default.HttpServerActionOutput,
                    MessageManagerExtensions.CreateEventMap("ac", $"HTTP server host {hostedPath}"));
            }
            catch (Exception ex)
            {
                messageManager.WriteError(task_id, $"Failed to decode file contents: {ex.Message}", "invalid_file_contents");
            }

            return Task.CompletedTask;
        }

        private Task Stop(string task_id)
        {
            string activeTaskId = Volatile.Read(ref start_task);
            if (string.IsNullOrEmpty(activeTaskId))
            {
                messageManager.WriteError(task_id, "No task_id specified, is the server running?", "server_not_running");
                return Task.CompletedTask;
            }

            if (!messageManager.TryGetJob(activeTaskId, out var job))
            {
                messageManager.WriteError(task_id, "Couldn't find job.", "job_not_found");
                return Task.CompletedTask;
            }

            job.cancellationtokensource.Cancel();
            messageManager.WriteJson(
                task_id,
                new HttpServerActionOutput
                {
                    Action = "stop",
                    Stopped = true,
                },
                HttpServerJsonContext.Default.HttpServerActionOutput);
            return Task.CompletedTask;
        }
    }
}