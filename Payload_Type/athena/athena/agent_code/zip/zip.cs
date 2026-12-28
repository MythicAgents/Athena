using System.IO.Compression;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    internal sealed class ZipOutput
    {
        [JsonPropertyName("source")]
        public string Source { get; set; } = string.Empty;

        [JsonPropertyName("destination")]
        public string Destination { get; set; } = string.Empty;

        [JsonPropertyName("created")]
        public bool Created { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(ZipOutput))]
    internal partial class ZipJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "zip";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            ZipArgs? args;
            try
            {
                args = WireJson.Deserialize<ZipArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (args is null || !args.Validate())
            {
                _messageManager.WriteError(job.task.id, "Failed to validate arguments", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (!Directory.Exists(args.source))
            {
                _messageManager.WriteError(job.task.id, "Source folder doesn't exist", "not_found");
                return Task.CompletedTask;
            }

            if (File.Exists(args.destination))
            {
                _messageManager.WriteError(job.task.id, "Destination already exists", "already_exists");
                return Task.CompletedTask;
            }

            try
            {
                ZipFile.CreateFromDirectory(args.source, args.destination, CompressionLevel.SmallestSize, false);

                var output = new ZipOutput
                {
                    Source = args.source,
                    Destination = args.destination,
                    Created = true,
                };

                _messageManager.WriteJson(
                    job.task.id,
                    output,
                    ZipJsonContext.Default.ZipOutput,
                    MessageManagerExtensions.CreateEventMap("fw", $"{args.destination} (from {args.source})"));
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "zip_error");
            }

            return Task.CompletedTask;
        }
    }
}
