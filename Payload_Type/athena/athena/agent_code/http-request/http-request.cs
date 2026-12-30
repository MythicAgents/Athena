using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    internal sealed class HttpRequestOutput
    {
        [JsonPropertyName("url")]
        public string Url { get; set; } = string.Empty;

        [JsonPropertyName("method")]
        public string Method { get; set; } = string.Empty;

        [JsonPropertyName("status_code")]
        public int StatusCode { get; set; }

        [JsonPropertyName("body")]
        public string Body { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(HttpRequestOutput))]
    internal partial class HttpRequestJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        private static readonly HashSet<string> AllowedMethods = new(StringComparer.OrdinalIgnoreCase)
        {
            "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS",
        };

        private static readonly HttpClient _defaultHttpClient = new(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseCookies = false
        });

        private readonly HttpClient _httpClient;

        public string Name => "http-request";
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
                    messageManager.WriteError(job.task.id, "A URL needs to be specified.", "missing_url");
                    return;
                }

                string normalizedMethod = ResolveMethod(args);
                if (!AllowedMethods.Contains(normalizedMethod))
                {
                    string rawMethod = args.GetValueOrDefault("method") ?? string.Empty;
                    messageManager.WriteError(job.task.id, $"Unsupported HTTP method '{rawMethod}'.", "invalid_method");
                    return;
                }

                var method = new HttpMethod(normalizedMethod);
                using var request = new HttpRequestMessage(method, url);

                args.TryGetValue("body", out var body);
                if (ShouldAttachBody(method, body))
                {
                    request.Content = new StringContent(body ?? string.Empty, Encoding.UTF8);
                }

                ApplyCookies(request, args);
                ApplyHeaders(request, args);

                using var response = await _httpClient.SendAsync(request);
                string responseBody = await response.Content.ReadAsStringAsync();

                var payload = new HttpRequestOutput
                {
                    Url = url,
                    Method = method.Method,
                    StatusCode = (int)response.StatusCode,
                    Body = responseBody,
                };

                string? host = Uri.TryCreate(url, UriKind.Absolute, out Uri? parsedUri) && !string.IsNullOrWhiteSpace(parsedUri.Host)
                    ? parsedUri.Host
                    : null;

                messageManager.WriteJson(
                    job.task.id,
                    payload,
                    HttpRequestJsonContext.Default.HttpRequestOutput,
                    MessageManagerExtensions.CreateEventMap("nc", $"HTTP {method.Method} {url}", host));
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, e.Message, "http_request_error");
            }
        }

        private static string ResolveMethod(Dictionary<string, string> args)
        {
            if (!args.TryGetValue("method", out var methodStr) || string.IsNullOrWhiteSpace(methodStr))
            {
                return "GET";
            }

            return methodStr.Trim().ToUpperInvariant();
        }

        private static bool ShouldAttachBody(HttpMethod method, string? body)
        {
            if (method == HttpMethod.Post)
            {
                return true;
            }

            return !string.IsNullOrEmpty(body) && method != HttpMethod.Get && method != HttpMethod.Head;
        }

        private static void ApplyCookies(HttpRequestMessage request, Dictionary<string, string> args)
        {
            if (!args.TryGetValue("cookies", out var cookiesJson) ||
                string.IsNullOrEmpty(cookiesJson) ||
                !cookiesJson.StartsWith('{'))
            {
                return;
            }

            Dictionary<string, string>? cookies = WireJson.Deserialize<Dictionary<string, string>>(cookiesJson);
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

            Dictionary<string, string>? headers = WireJson.Deserialize<Dictionary<string, string>>(headersJson);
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