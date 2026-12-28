using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    internal sealed class CatOutput
    {
        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        [JsonPropertyName("content")]
        public string Content { get; set; } = string.Empty;

        [JsonPropertyName("bytes")]
        public long Bytes { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(CatOutput))]
    internal partial class CatJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "cat";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            try
            {
                Dictionary<string, string>? args = Misc.ConvertJsonStringToDict(job.task.parameters);
                if (args is null || !args.TryGetValue("path", out string? rawPath) || string.IsNullOrWhiteSpace(rawPath))
                {
                    _messageManager.WriteError(job.task.id, "Missing path parameter", "invalid_arguments");
                    return Task.CompletedTask;
                }

                string cleanPath = PathHelper.ExpandPath(rawPath);
                if (!File.Exists(cleanPath))
                {
                    _messageManager.WriteError(job.task.id, "File does not exist", "not_found");
                    return Task.CompletedTask;
                }

                long fileBytes = new FileInfo(cleanPath).Length;
                string fileContents = File.ReadAllText(cleanPath) ?? string.Empty;

                var output = new CatOutput
                {
                    Path = cleanPath,
                    Content = fileContents,
                    Bytes = fileBytes,
                };

                _messageManager.WriteJson(
                    job.task.id,
                    output,
                    CatJsonContext.Default.CatOutput,
                    MessageManagerExtensions.CreateEventMap("fo", cleanPath));
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "cat_error");
            }

            return Task.CompletedTask;
        }
    }
}
