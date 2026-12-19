using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    internal sealed class WhoamiOutput
    {
        [JsonPropertyName("user")]
        public string User { get; set; } = string.Empty;

        [JsonPropertyName("domain")]
        public string Domain { get; set; } = string.Empty;

        [JsonPropertyName("full_name")]
        public string FullName { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(WhoamiOutput))]
    internal partial class WhoamiJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "whoami";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            try
            {
                string domain = Environment.UserDomainName;
                string user = Environment.UserName;
                string fullName = string.IsNullOrEmpty(domain) ? user : $"{domain}\\{user}";

                var output = new WhoamiOutput
                {
                    User = user,
                    Domain = domain,
                    FullName = fullName,
                };

                _messageManager.WriteJson(job.task.id, output, WhoamiJsonContext.Default.WhoamiOutput);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "whoami_error");
            }

            return Task.CompletedTask;
        }
    }
}
