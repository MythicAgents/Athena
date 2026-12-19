using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using rm;
using System.Net;

namespace Agent
{
    public class Plugin : IPlugin
    {
        public string Name => "rm";
        private IMessageManager messageManager { get; set; }
        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }
        public async Task Execute(ServerJob job)
        {
            RmArgs? args = WireJson.Deserialize<RmArgs>(job.task.parameters);

            string message = string.Empty;
            if (args is null || !args.Validate(out message))
            {
                messageManager.Write(string.IsNullOrEmpty(message) ? "Invalid parameters." : message, job.task.id, true, "error");
                return;
            }

            try
            {
                FileAttributes attr = File.GetAttributes(args.path);
                if (attr.HasFlag(FileAttributes.Directory))
                {
                    Directory.Delete(args.path, true);
                }
                else
                {
                    File.Delete(args.path);
                }

                bool isRemote = PathHelper.IsRemoteWindowsHost(args.host);
                string resolvedHost = isRemote
                    ? args.host.Trim().TrimStart('\\')
                    : Dns.GetHostName();
                string reportedPath = isRemote
                    ? StripUncHostPrefix(args.path, resolvedHost)
                    : Path.GetFullPath(args.path);

                messageManager.AddTaskResponse(new FileDeletedTaskResponse
                {
                    task_id = job.task.id,
                    user_output = $"{args.path} removed.",
                    completed = true,
                    removed_files = new List<DeletedFile>
                    {
                        new DeletedFile
                        {
                            host = resolvedHost,
                            path = reportedPath,
                        }
                    },
                }.ToJson());
            }
            catch (Exception e)
            {
                messageManager.Write(e.ToString(), job.task.id, true, "error");
            }
        }

        private static string StripUncHostPrefix(string fullUncPath, string host)
        {
            string prefix = @"\\" + host + @"\";
            if (fullUncPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return fullUncPath.Substring(prefix.Length);
            }
            return fullUncPath;
        }
    }
}
