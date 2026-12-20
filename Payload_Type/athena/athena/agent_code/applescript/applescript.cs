using Agent.Framework;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using applescript;
using System.Text.Json.Serialization;

namespace Agent
{
    internal sealed class AppleScriptOutput
    {
        [JsonPropertyName("output")]
        public string Output { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(AppleScriptOutput))]
    internal partial class AppleScriptOutputJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "applescript";
        private IMessageManager messageManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }

        public async Task Execute(ServerJob job)
        {
            AppleScriptArgs? args;
            try
            {
                args = WireJson.Deserialize<AppleScriptArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return;
            }

            if (args is null)
            {
                messageManager.WriteError(job.task.id, "No valid scripts provided.", "invalid_arguments");
                return;
            }

            try
            {
                string output;
                if (!string.IsNullOrEmpty(args.code))
                {
                    output = AppleScript.Run(args.code) ?? string.Empty;
                }
                else if (!string.IsNullOrEmpty(args.scriptcontents))
                {
                    output = AppleScript.Run(Misc.Base64DecodeToByteArray(args.scriptcontents)) ?? string.Empty;
                }
                else
                {
                    messageManager.WriteError(job.task.id, "No valid scripts provided.", "invalid_arguments");
                    return;
                }

                messageManager.WriteJson(
                    job.task.id,
                    new AppleScriptOutput { Output = output },
                    AppleScriptOutputJsonContext.Default.AppleScriptOutput);
            }
            catch (Exception e)
            {
                string message = string.IsNullOrWhiteSpace(e.Message) ? e.ToString() : e.Message;
                messageManager.WriteError(job.task.id, message, "execution_failed");
            }
        }
    }
}
