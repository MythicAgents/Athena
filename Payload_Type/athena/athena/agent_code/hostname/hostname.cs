using System.Net;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    internal sealed class HostnameOutput
    {
        [JsonPropertyName("hostname")]
        public string Hostname { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(HostnameOutput))]
    internal partial class HostnameJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "hostname";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            try
            {
                var output = new HostnameOutput
                {
                    Hostname = Dns.GetHostName(),
                };

                _messageManager.WriteJson(job.task.id, output, HostnameJsonContext.Default.HostnameOutput);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "hostname_error");
            }

            return Task.CompletedTask;
        }
    }
}
