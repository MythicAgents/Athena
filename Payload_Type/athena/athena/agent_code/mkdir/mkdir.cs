using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    internal sealed class MkdirOutput
    {
        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        [JsonPropertyName("created")]
        public bool Created { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(MkdirOutput))]
    internal partial class MkdirJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "mkdir";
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
                    _messageManager.WriteError(job.task.id, "No path provided.", "invalid_arguments");
                    return Task.CompletedTask;
                }

                string dirPath = PathHelper.ExpandPath(rawPath);
                DirectoryInfo dir = Directory.CreateDirectory(dirPath);

                var output = new MkdirOutput
                {
                    Path = dir.FullName,
                    Created = true,
                };

                _messageManager.WriteJson(
                    job.task.id,
                    output,
                    MkdirJsonContext.Default.MkdirOutput,
                    MessageManagerExtensions.CreateEventMap("fc", dir.FullName));
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "mkdir_error");
            }

            return Task.CompletedTask;
        }
    }
}
