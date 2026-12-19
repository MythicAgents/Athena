using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    internal sealed class ConfigOutput
    {
        [JsonPropertyName("sleep")]
        public int Sleep { get; set; }

        [JsonPropertyName("jitter")]
        public int Jitter { get; set; }

        [JsonPropertyName("chunk_size")]
        public int ChunkSize { get; set; }

        [JsonPropertyName("inject")]
        public int Inject { get; set; }

        [JsonPropertyName("pretty_output")]
        public bool PrettyOutput { get; set; }

        [JsonPropertyName("debug")]
        public bool Debug { get; set; }

        [JsonPropertyName("kill_date")]
        public string KillDate { get; set; } = string.Empty;

        [JsonPropertyName("updated")]
        public List<string> Updated { get; set; } = new();

        [JsonPropertyName("warnings")]
        public List<string> Warnings { get; set; } = new();
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(ConfigUpdateArgs))]
    [JsonSerializable(typeof(ConfigOutput))]
    internal partial class ConfigJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "config";
        private readonly IAgentConfig _config;
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
            _config = config;
        }

        public Task Execute(ServerJob job)
        {
            try
            {
                ConfigUpdateArgs? args = JsonSerializer.Deserialize(
                    job.task.parameters,
                    ConfigJsonContext.Default.ConfigUpdateArgs);

                if (args is null)
                {
                    _messageManager.WriteError(job.task.id, "Invalid parameters", "invalid_parameters");
                    return Task.CompletedTask;
                }

                var updated = new List<string>();
                var warnings = new List<string>();

                ApplyNumericUpdates(args, updated, warnings);
                ApplyBooleanUpdates(args, updated, warnings);
                ApplyKillDateUpdate(args, updated, warnings);

                var output = new ConfigOutput
                {
                    Sleep = _config.sleep,
                    Jitter = _config.jitter,
                    ChunkSize = _config.chunk_size,
                    Inject = _config.inject,
                    PrettyOutput = _config.prettyOutput,
                    Debug = _config.debug,
                    KillDate = _config.killDate == DateTime.MinValue
                        ? string.Empty
                        : _config.killDate.ToString("O", CultureInfo.InvariantCulture),
                    Updated = updated,
                    Warnings = warnings,
                };

                _messageManager.WriteJson(job.task.id, output, ConfigJsonContext.Default.ConfigOutput);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "config_error");
            }

            return Task.CompletedTask;
        }

        private void ApplyNumericUpdates(ConfigUpdateArgs args, List<string> updated, List<string> warnings)
        {
            if (args.sleep >= 0)
            {
                _config.sleep = args.sleep;
                updated.Add("sleep");
            }

            if (args.jitter >= 0)
            {
                _config.jitter = args.jitter;
                updated.Add("jitter");
            }

            if (args.chunk_size > 0)
            {
                _config.chunk_size = args.chunk_size;
                updated.Add("chunk_size");
            }
            else if (args.chunk_size == 0)
            {
                warnings.Add("Invalid chunk size: chunk_size must be greater than 0");
            }

            if (args.inject >= 0)
            {
                _config.inject = args.inject;
                updated.Add("inject");
            }
        }

        private void ApplyBooleanUpdates(ConfigUpdateArgs args, List<string> updated, List<string> warnings)
        {
            string? prettyArg = !string.IsNullOrEmpty(args.prettyOutput) ? args.prettyOutput : args.pretty_output;
            if (!string.IsNullOrEmpty(prettyArg))
            {
                if (bool.TryParse(prettyArg, out bool prettyOutput))
                {
                    _config.prettyOutput = prettyOutput;
                    updated.Add("pretty_output");
                }
                else
                {
                    warnings.Add($"Invalid prettyOutput value: {prettyArg}");
                }
            }

            if (!string.IsNullOrEmpty(args.debug))
            {
                if (bool.TryParse(args.debug, out bool debug))
                {
                    _config.debug = debug;
                    updated.Add("debug");
                }
                else
                {
                    warnings.Add($"Invalid debug value: {args.debug}");
                }
            }
        }

        private void ApplyKillDateUpdate(ConfigUpdateArgs args, List<string> updated, List<string> warnings)
        {
            if (string.IsNullOrEmpty(args.killdate))
            {
                return;
            }

            if (DateTime.TryParse(args.killdate, out DateTime killDate) ||
                DateTime.TryParse(args.killdate, CultureInfo.InvariantCulture, DateTimeStyles.None, out killDate))
            {
                if (killDate != DateTime.MinValue)
                {
                    _config.killDate = killDate;
                    updated.Add("kill_date");
                }
            }
            else
            {
                warnings.Add($"Invalid date format: {args.killdate}");
            }
        }
    }
}
