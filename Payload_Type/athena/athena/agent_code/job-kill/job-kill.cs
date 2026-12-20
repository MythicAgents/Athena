using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    internal sealed class JobKillOutput
    {
        [JsonPropertyName("job_id")]
        public string JobId { get; set; } = string.Empty;

        [JsonPropertyName("cancelled")]
        public bool Cancelled { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(JobKillOutput))]
    internal partial class JobKillJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "job-kill";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            Dictionary<string, string>? args;
            try
            {
                args = Misc.ConvertJsonStringToDict(job.task.parameters);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (args is null || !args.TryGetValue("id", out string? id) || string.IsNullOrEmpty(id))
            {
                _messageManager.WriteError(job.task.id, "Missing job id.", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (!_messageManager.TryGetJob(id, out ServerJob jobToKill) || jobToKill is null)
            {
                _messageManager.WriteError(job.task.id, "Job not found.", "not_found");
                return Task.CompletedTask;
            }

            try
            {
                jobToKill.cancellationtokensource?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            var output = new JobKillOutput
            {
                JobId = id,
                Cancelled = true,
            };

            _messageManager.WriteJson(job.task.id, output, JobKillJsonContext.Default.JobKillOutput);
            return Task.CompletedTask;
        }
    }
}
