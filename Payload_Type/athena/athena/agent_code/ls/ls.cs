using System.Net;
using Agent.Interfaces;
using Agent.Utilities;
using Agent.Models;
using ls;
using System.Text.Json;

namespace Agent
{
    public class Plugin : IPlugin
    {

        public string Name => "ls";
        private IMessageManager messageManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }
        public async Task Execute(ServerJob job)
        {
            LsArgs? args;
            try
            {
                args = WireJson.Deserialize<LsArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return;
            }

            if (args is null || !args.Validate())
            {
                messageManager.WriteError(job.task.id, "Failed to parse arguments", "invalid_arguments");
                return;
            }

            if (!PathHelper.IsRemoteWindowsHost(args.host))
            {
                messageManager.AddTaskResponse(LocalListing.GetLocalListing(args.path, job.task.id));
            }
            else
            {
                string uncPath = PathHelper.ResolveRemoteUncPath(args.path, args.host);
                messageManager.AddTaskResponse(RemoteListing.GetRemoteListing(uncPath, args.host, job.task.id));
            }
        }
    }
}

