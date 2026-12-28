using Agent.Interfaces;
using Agent.Models;
using System.Text.Json.Serialization;

namespace Agent
{
    internal sealed class TimestompOutput
    {
        [JsonPropertyName("source")]
        public string Source { get; set; } = string.Empty;

        [JsonPropertyName("destination")]
        public string Destination { get; set; } = string.Empty;

        [JsonPropertyName("timestomped")]
        public bool Timestomped { get; set; }

        [JsonPropertyName("creation_time_utc")]
        public string CreationTimeUtc { get; set; } = string.Empty;

        [JsonPropertyName("last_write_time_utc")]
        public string LastWriteTimeUtc { get; set; } = string.Empty;

        [JsonPropertyName("last_access_time_utc")]
        public string LastAccessTimeUtc { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(TimestompOutput))]
    internal partial class TimestompJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "timestomp";
        private IMessageManager messageManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            TimeStompArgs? args;
            try
            {
                args = WireJson.Deserialize<TimeStompArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (args is null)
            {
                messageManager.WriteError(job.task.id, "Invalid arguments.", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (!args.Validate(out string validationError))
            {
                messageManager.WriteError(job.task.id, validationError, "invalid_arguments");
                return Task.CompletedTask;
            }

            try
            {
                DateTime ct = File.GetCreationTime(args.source);
                DateTime lwt = File.GetLastWriteTime(args.source);
                DateTime lat = File.GetLastAccessTime(args.source);

                File.SetCreationTime(args.destination, ct);
                File.SetLastWriteTime(args.destination, lwt);
                File.SetLastAccessTime(args.destination, lat);

                messageManager.WriteJson(
                    job.task.id,
                    new TimestompOutput
                    {
                        Source = args.source,
                        Destination = args.destination,
                        Timestomped = true,
                        CreationTimeUtc = ct.ToUniversalTime().ToString("O"),
                        LastWriteTimeUtc = lwt.ToUniversalTime().ToString("O"),
                        LastAccessTimeUtc = lat.ToUniversalTime().ToString("O"),
                    },
                    TimestompJsonContext.Default.TimestompOutput,
                    MessageManagerExtensions.CreateEventMap("fm", $"Timestomp {args.destination} from {args.source}"));
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, $"Failed to timestomp '{args.destination}': {e.Message}", "timestomp_error");
            }

            return Task.CompletedTask;
        }
    }
}