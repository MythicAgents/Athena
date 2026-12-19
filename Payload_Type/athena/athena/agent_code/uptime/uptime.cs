using System.Globalization;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    internal sealed class UptimeOutput
    {
        [JsonPropertyName("current_time_utc")]
        public string CurrentTimeUtc { get; set; } = string.Empty;

        [JsonPropertyName("uptime_ms")]
        public long UptimeMs { get; set; }

        [JsonPropertyName("days")]
        public int Days { get; set; }

        [JsonPropertyName("hours")]
        public int Hours { get; set; }

        [JsonPropertyName("minutes")]
        public int Minutes { get; set; }

        [JsonPropertyName("seconds")]
        public int Seconds { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(UptimeOutput))]
    internal partial class UptimeJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "uptime";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            try
            {
                long uptimeMs = Environment.TickCount64;
                TimeSpan uptime = TimeSpan.FromMilliseconds(uptimeMs);

                var output = new UptimeOutput
                {
                    CurrentTimeUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    UptimeMs = uptimeMs,
                    Days = uptime.Days,
                    Hours = uptime.Hours,
                    Minutes = uptime.Minutes,
                    Seconds = uptime.Seconds,
                };

                _messageManager.WriteJson(job.task.id, output, UptimeJsonContext.Default.UptimeOutput);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "uptime_error");
            }

            return Task.CompletedTask;
        }
    }
}
