using System.Collections;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    public class Plugin : IPlugin
    {
        public string Name => "env";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            try
            {
                IDictionary rawVars = Environment.GetEnvironmentVariables();
                var entries = new List<KeyValuePair<string, string>>(rawVars.Count);

                foreach (DictionaryEntry entry in rawVars)
                {
                    string? key = entry.Key?.ToString();
                    if (string.IsNullOrEmpty(key))
                    {
                        continue;
                    }

                    entries.Add(new KeyValuePair<string, string>(key, entry.Value?.ToString() ?? string.Empty));
                }

                entries.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key));

                var envVars = new Dictionary<string, string>(entries.Count, StringComparer.Ordinal);
                foreach (var kvp in entries)
                {
                    envVars[kvp.Key] = kvp.Value;
                }

                _messageManager.WriteJson(
                    job.task.id,
                    envVars,
                    StructuredOutputJsonContext.Default.DictionaryStringString);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "env_error");
            }

            return Task.CompletedTask;
        }
    }
}
