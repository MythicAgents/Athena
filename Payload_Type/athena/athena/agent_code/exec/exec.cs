using Agent.Interfaces;
using System.Text.Json;
using Agent.Models;

namespace Agent
{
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
            ExecArgs? args;
            try
            {
                args = JsonSerializer.Deserialize<ExecArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.AddTaskResponse(new TaskResponse()
                {
                    task_id = job.task.id,
                    user_output = $"Failed to parse arguments: {e.Message}",
                    status = "error",
                    completed = true
                });
                return;
            }

            if (args is null)
            {
                messageManager.AddTaskResponse(new TaskResponse()
                {
                    task_id = job.task.id,
                    user_output = "Args is null",
                    status = "error",
                    completed = true
                });
                return;
            }

            if (string.IsNullOrEmpty(args.commandline))
            {
                messageManager.AddTaskResponse(new TaskResponse()
                {
                    task_id = job.task.id,
                    user_output = "Missing commandline",
                    status = "error",
                    completed = true
                });
                return;
            }

            if (await this.spawner.Spawn(args.getSpawnOptions(job.task.id)))
            {
                messageManager.AddTaskResponse(new TaskResponse()
                {
                    task_id = job.task.id,
                    user_output = "Process Spawned",
                    completed = true
                });
                return;
            }

            messageManager.AddTaskResponse(new TaskResponse()
            {
                task_id = job.task.id,
                user_output = "Failed to spawn process.",
                status = "error",
                completed = true
            });
        }
    }
}
