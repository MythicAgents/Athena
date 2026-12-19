using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    internal sealed class JobEntry
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("command")]
        public string Command { get; set; } = string.Empty;

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(List<JobEntry>))]
    [JsonSerializable(typeof(JobEntry))]
    internal partial class JobsJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "jobs";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            Dictionary<string, ServerJob> jobs = _messageManager.GetJobs();
            var entries = new List<JobEntry>(jobs.Count);

            foreach (KeyValuePair<string, ServerJob> kvp in jobs)
            {
                ServerJob activeJob = kvp.Value;
                string status = activeJob.complete
                    ? "completed"
                    : (activeJob.started ? "started" : "queued");

                entries.Add(new JobEntry
                {
                    Id = activeJob.task?.id ?? kvp.Key,
                    Command = activeJob.task?.command ?? string.Empty,
                    Status = status,
                });
            }

            _messageManager.WriteJson(job.task.id, entries, JobsJsonContext.Default.ListJobEntry);
            return Task.CompletedTask;
        }
    }
}
