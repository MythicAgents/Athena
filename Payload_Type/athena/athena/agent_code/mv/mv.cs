using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    internal sealed class MvOutput
    {
        [JsonPropertyName("source")]
        public string Source { get; set; } = string.Empty;

        [JsonPropertyName("destination")]
        public string Destination { get; set; } = string.Empty;

        [JsonPropertyName("moved")]
        public bool Moved { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(MvOutput))]
    internal partial class MvJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "mv";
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
                if (args is null ||
                    !args.TryGetValue("source", out string? rawSource) ||
                    !args.TryGetValue("destination", out string? rawDestination) ||
                    string.IsNullOrEmpty(rawSource) ||
                    string.IsNullOrEmpty(rawDestination))
                {
                    _messageManager.WriteError(job.task.id, "Missing required parameters", "invalid_arguments");
                    return Task.CompletedTask;
                }

                string source = PathHelper.ExpandPath(rawSource);
                string destination = PathHelper.ExpandPath(rawDestination);
                FileAttributes attr = File.GetAttributes(source);

                if (attr.HasFlag(FileAttributes.Directory))
                {
                    Directory.Move(source, destination);
                }
                else
                {
                    if (Directory.Exists(destination))
                    {
                        destination = Path.Combine(destination, Path.GetFileName(source));
                    }

                    File.Move(source, destination);
                }

                var output = new MvOutput
                {
                    Source = source,
                    Destination = destination,
                    Moved = true,
                };

                _messageManager.WriteJson(
                    job.task.id,
                    output,
                    MvJsonContext.Default.MvOutput,
                    MessageManagerExtensions.CreateEventsMap(
                        ("fw", destination, null),
                        ("fd", source, null)));
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "mv_error");
            }

            return Task.CompletedTask;
        }
    }
}
