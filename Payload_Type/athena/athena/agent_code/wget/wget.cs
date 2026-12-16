using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    public class Plugin : IPlugin
    {
        private static readonly HttpClient _defaultHttpClient = new(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseCookies = false
        });

        private readonly HttpClient _httpClient;

        public string Name => "wget";
        private IMessageManager messageManager { get; set; }
        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this._httpClient = _defaultHttpClient;
        }

        internal Plugin(IMessageManager messageManager, HttpMessageHandler handler)
        {
            this.messageManager = messageManager;
            this._httpClient = new HttpClient(handler);
        }
        public async Task Execute(ServerJob job)
        {
            try
            {
                Dictionary<string, string> args = Misc.ConvertJsonStringToDict(job.task.parameters);
                if (!args.TryGetValue("url", out var url) || string.IsNullOrWhiteSpace(url))
                {
                    messageManager.AddTaskResponse(new TaskResponse()
                    {
                        completed = true,
                        task_id = job.task.id,
                        user_output = "A URL needs to be specified.",
                        status = "error"
                    });
                    return;
                }

                bool isPost = args.TryGetValue("method", out var methodStr) &&
                              string.Equals(methodStr, "post", StringComparison.OrdinalIgnoreCase);

                using var request = new HttpRequestMessage(isPost ? HttpMethod.Post : HttpMethod.Get, url);

                if (isPost)
                {
                    args.TryGetValue("body", out var body);
                    request.Content = new StringContent(body ?? string.Empty, Encoding.UTF8);
                }

                ApplyCookies(request, args);
                ApplyHeaders(request, args);

                using var response = await _httpClient.SendAsync(request);
                string responseBody = await response.Content.ReadAsStringAsync();

                messageManager.AddTaskResponse(new TaskResponse()
                {
                    completed = true,
                    user_output = responseBody,
                    task_id = job.task.id
                });
            }
            catch (Exception e)
            {
                messageManager.Write(e.ToString(), job.task.id, true, "error");
            }
        }

        private static void ApplyCookies(HttpRequestMessage request, Dictionary<string, string> args)
        {
            if (!args.TryGetValue("cookies", out var cookiesJson) ||
                string.IsNullOrEmpty(cookiesJson) ||
                !cookiesJson.StartsWith('{'))
            {
                return;
            }

            Dictionary<string, string>? cookies = JsonSerializer.Deserialize<Dictionary<string, string>>(cookiesJson);
            if (cookies is null || cookies.Count == 0)
            {
                return;
            }

            string cookieHeader = string.Join("; ", cookies.Select(kvp => $"{kvp.Key}={kvp.Value}"));
            request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        }

        private static void ApplyHeaders(HttpRequestMessage request, Dictionary<string, string> args)
        {
            if (!args.TryGetValue("headers", out var headersJson) ||
                string.IsNullOrEmpty(headersJson) ||
                !headersJson.StartsWith('{'))
            {
                return;
            }

            Dictionary<string, string>? headers = JsonSerializer.Deserialize<Dictionary<string, string>>(headersJson);
            if (headers is null)
            {
                return;
            }

            foreach (var kvp in headers)
            {
                if (string.Equals(kvp.Key, "host", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.Host = kvp.Value;
                    continue;
                }

                if (!request.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value) && request.Content is not null)
                {
                    request.Content.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
                }
            }
        }
    }
}