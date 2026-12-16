using Agent.Interfaces;
using System.Collections.Concurrent;
using System.Text.Json;
using Agent.Models;
using http_server;
using System.Net;
using Agent.Utilities;
using System.Text;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;

namespace Agent
{
    public class Plugin : IPlugin
    {
        public string Name => "http-server";
        private IMessageManager messageManager { get; set; }
        private ConcurrentDictionary<string, byte[]> availableFiles;
        private string start_task = String.Empty;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.availableFiles = new ConcurrentDictionary<string, byte[]>();
        }

        public async Task Execute(ServerJob job)
        {
            HttpServerArgs? args;
            try
            {
                args = JsonSerializer.Deserialize<HttpServerArgs>(job.task.parameters);
            }
            catch (Exception ex)
            {
                messageManager.WriteLine($"Failed to parse parameters: {ex.Message}", job.task.id, true, "error");
                return;
            }

            if (args is null || !args.Validate())
            {
                messageManager.WriteLine("Failed to validate params", job.task.id, true, "error");
                return;
            }

            switch (args.action.ToLower())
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
                    StringBuilder sb = new StringBuilder();
                    foreach (var file in availableFiles)
                    {
                        sb.AppendLine(file.Key);
                    }
                    messageManager.WriteLine(sb.ToString(), job.task.id, true);
                    break;
                default:
                    break;
            }
        }
        private async Task Start(int port, CancellationTokenSource cts, string task_id, bool ssl)
        {
            availableFiles = new ConcurrentDictionary<string, byte[]>();
            using (HttpListener listener = new HttpListener())
            {
                listener.Prefixes.Add($"http://localhost:{port}/");
                if (ssl)
                {
                    listener.Prefixes.Add($"https://localhost:{port}/");
                }

                try
                {
                    listener.Start();
                }
                catch (Exception e)
                {
                    messageManager.WriteLine(e.ToString(), task_id, true, "error");
                    return;
                }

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

                this.start_task = task_id;
                messageManager.WriteLine("Started on port " + port, task_id, false);

                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        HttpListenerContext context = await listener.GetContextAsync();
                        _ = HandleRequestAsync(context);
                    }
                    catch (Exception ex) when (!cts.IsCancellationRequested)
                    {
                        messageManager.Write(ex.ToString(), task_id, false, "error");
                    }
                    catch (Exception)
                    {
                        break;
                    }
                }
            }
            messageManager.WriteLine("Server exit.", task_id, true);
            start_task = String.Empty;
        }
        private async Task HandleRequestAsync(HttpListenerContext context)
        {
            if (context is null || context.Request is null || context.Request.Url is null)
            {
                return;
            }

            try
            {
                messageManager.WriteLine($"[{DateTime.Now}] Request for {context.Request.Url} from {context.Request.RemoteEndPoint}", start_task, false);
                string requestUrl = context.Request.Url.LocalPath.TrimStart('/');

                if (string.Equals(context.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    string responseContent = "{}";
                    context.Response.StatusCode = (int)HttpStatusCode.OK;
                    byte[] responseBytes = Encoding.ASCII.GetBytes(responseContent);
                    await context.Response.OutputStream.WriteAsync(responseBytes, 0, responseBytes.Length);
                    if (context.Request.ContentLength64 > 0)
                    {
                        using var stream = new MemoryStream();
                        await context.Request.InputStream.CopyToAsync(stream);
                        string postBody = Encoding.UTF8.GetString(stream.ToArray());
                        //Future TODO: Change this to upload a file rather than print to console
                        messageManager.WriteLine(postBody, start_task, false);
                    }
                    return;
                }

                if (!availableFiles.TryGetValue(requestUrl, out byte[]? fileContent))
                {
                    context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                    return;
                }

                context.Response.StatusCode = (int)HttpStatusCode.OK;
                context.Response.ContentType = "application/octet-stream";
                context.Response.ContentLength64 = fileContent.Length;

                await context.Response.OutputStream.WriteAsync(fileContent, 0, fileContent.Length);
            }
            catch (Exception ex)
            {
                messageManager.WriteLine(ex.ToString(), start_task, false, "error");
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
                byte[] fileContent = Misc.Base64DecodeToByteArray(fileContents);
                availableFiles[fileName] = fileContent;
                messageManager.Write($"{fileName} available at /{fileName}", task_id, true);
            }
            catch (Exception ex)
            {
                messageManager.WriteLine($"Failed to decode file contents: {ex.Message}", task_id, true, "error");
            }

            return Task.CompletedTask;
        }
        private Task Stop(string task_id)
        {
            if (string.IsNullOrEmpty(start_task))
            {
                messageManager.WriteLine("No task_id specified, is the server running?", task_id, true, "error");
                return Task.CompletedTask;
            }

            if (!messageManager.TryGetJob(start_task, out var job))
            {
                messageManager.WriteLine("Couldn't find job.", task_id, true, "error");
                return Task.CompletedTask;
            }

            job.cancellationtokensource.Cancel();
            messageManager.WriteLine("Server tasked to exit.", task_id, true);
            return Task.CompletedTask;
        }
    }
}