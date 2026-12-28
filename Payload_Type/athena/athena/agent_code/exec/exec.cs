using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    internal sealed class ExecOutput
    {
        [JsonPropertyName("command")]
        public string Command { get; set; } = string.Empty;

        [JsonPropertyName("spoofed_command")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SpoofedCommand { get; set; }

        [JsonPropertyName("parent")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int Parent { get; set; }

        [JsonPropertyName("suspended")]
        public bool Suspended { get; set; }

        [JsonPropertyName("output_captured")]
        public bool OutputCaptured { get; set; }

        [JsonPropertyName("started")]
        public bool Started { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(ExecOutput))]
    internal partial class ExecJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "exec";
        private IMessageManager messageManager { get; set; }
        private ISpawner spawner { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.spawner = spawner;
        }

        public async Task Execute(ServerJob job)
        {
            try
            {
                ExecArgs? args;
                try
                {
                    args = WireJson.Deserialize<ExecArgs>(job.task.parameters);
                }
                catch (Exception e)
                {
                    messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                    return;
                }

                if (args is null)
                {
                    messageManager.WriteError(job.task.id, "Args is null", "invalid_arguments");
                    return;
                }

                if (string.IsNullOrEmpty(args.commandline))
                {
                    messageManager.WriteError(job.task.id, "Missing commandline", "invalid_arguments");
                    return;
                }

                SpawnOptions so = args.getSpawnOptions(job.task.id);
                so.output = args.output && !args.suspended;

                if (await this.spawner.Spawn(so))
                {
                    string evMsg = args.commandline;
                    if (!string.IsNullOrEmpty(args.spoofedcommandline))
                    {
                        evMsg += $" (spoofed: {args.spoofedcommandline})";
                    }
                    if (args.parent > 0)
                    {
                        evMsg += $" (ppid: {args.parent})";
                    }

                    if (!so.output)
                    {
                        var output = new ExecOutput
                        {
                            Command = args.commandline,
                            SpoofedCommand = string.IsNullOrEmpty(args.spoofedcommandline) ? null : args.spoofedcommandline,
                            Parent = args.parent,
                            Suspended = args.suspended,
                            OutputCaptured = so.output,
                            Started = true,
                        };

                        messageManager.WriteJson(
                            job.task.id,
                            output,
                            ExecJsonContext.Default.ExecOutput,
                            MessageManagerExtensions.CreateEventMap("pc", evMsg),
                            completed: true);
                    }
                    else
                    {
                        messageManager.WriteEvent(job.task.id, "pc", evMsg);
                    }
                    return;
                }

                messageManager.WriteError(job.task.id, "Failed to spawn process.", "spawn_failed");
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, e.Message, "exec_error");
            }
        }
    }
}
