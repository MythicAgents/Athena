
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    public class Plugin : IPlugin
    {
        public string Name => "mv";
        private IMessageManager messageManager { get; set; }
        private ITokenManager tokenManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.tokenManager = tokenManager;
        }
        public async Task Execute(ServerJob job)
        {
            Dictionary<string, string> args = Misc.ConvertJsonStringToDict(job.task.parameters);
            if (args.ContainsKey("source") && args.ContainsKey("destination"))
            {
                try
                {
                    string source = PathHelper.ExpandPath(args["source"]);
                    string destination = PathHelper.ExpandPath(args["destination"]);
                    FileAttributes attr = File.GetAttributes(source);

                    // Check if Directory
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

                    messageManager.AddTaskResponse(new TaskResponse
                    {
                        completed = true,
                        user_output = $"Moved {source} to {destination}",
                        task_id = job.task.id,
                    });
                }
                catch (Exception e)
                {
                    messageManager.Write(e.ToString(), job.task.id, true, "error");
                    return;
                }
            }
            else
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    completed = true,
                    user_output = "Missing Parameter",
                    task_id = job.task.id,
                });
            }
        }
    }
}
