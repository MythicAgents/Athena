using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    internal sealed class PwdOutput
    {
        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(PwdOutput))]
    internal partial class PwdJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "pwd";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            try
            {
                var output = new PwdOutput
                {
                    Path = Directory.GetCurrentDirectory(),
                };

                _messageManager.WriteJson(job.task.id, output, PwdJsonContext.Default.PwdOutput);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "pwd_error");
            }

            return Task.CompletedTask;
        }
    }
}
