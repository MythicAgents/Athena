using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    internal sealed class CdOutput
    {
        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(CdOutput))]
    internal partial class CdJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "cd";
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
                if (args is null || !args.TryGetValue("path", out string? rawPath) || string.IsNullOrEmpty(rawPath))
                {
                    _messageManager.WriteError(job.task.id, "Missing path parameter", "invalid_arguments");
                    return Task.CompletedTask;
                }

                string path = PathHelper.ExpandPath(rawPath);
                Directory.SetCurrentDirectory(path);

                var output = new CdOutput
                {
                    Path = Directory.GetCurrentDirectory(),
                };

                _messageManager.WriteJson(job.task.id, output, CdJsonContext.Default.CdOutput);
            }
            catch (DirectoryNotFoundException e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "not_found");
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "cd_error");
            }

            return Task.CompletedTask;
        }
    }
}
