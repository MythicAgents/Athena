using Agent.Interfaces;
using System.Text.Json;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    public class Plugin : IPlugin
    {
        public string Name => "jobkill";
        private IMessageManager messageManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            Dictionary<string, string> args = Misc.ConvertJsonStringToDict(job.task.parameters);
            if (!args.TryGetValue("id", out var id) || string.IsNullOrEmpty(id))
            {
                messageManager.AddTaskResponse(new TaskResponse()
                {
                    task_id = job.task.id,
                    user_output = "Missing job id.",
                    status = "error",
                    completed = true
                });
                return Task.CompletedTask;
            }

            if (!this.messageManager.TryGetJob(id, out ServerJob jobToKill) || jobToKill is null)
            {
                messageManager.AddTaskResponse(new TaskResponse()
                {
                    task_id = job.task.id,
                    user_output = "Job not found.",
                    status = "error",
                    completed = true
                });
                return Task.CompletedTask;
            }

            try
            {
                jobToKill.cancellationtokensource?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            messageManager.AddTaskResponse(new TaskResponse()
            {
                task_id = job.task.id,
                user_output = "Cancellation request sent.",
                completed = true
            });
            return Task.CompletedTask;
        }
    }
}
