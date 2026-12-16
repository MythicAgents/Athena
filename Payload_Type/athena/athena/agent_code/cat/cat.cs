using Agent.Interfaces;
using System;
using System.Collections.Generic;
using System.Collections;
using System.Text;
using System.Text.Json;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    public class Plugin : IPlugin
    {
        public string Name => "cat";
        private IMessageManager messageManager { get; set; }
        private ITokenManager tokenManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.tokenManager = tokenManager;
        }

        public async Task Execute(ServerJob job)
        {
            try
            {
                Dictionary<string, string>? args = Misc.ConvertJsonStringToDict(job.task.parameters);
                if (args is null || !args.TryGetValue("path", out var rawPath) || string.IsNullOrWhiteSpace(rawPath))
                {
                    messageManager.Write("Missing path parameter", job.task.id, true, "error");
                    return;
                }

                string cleanPath = rawPath.Replace("\"", string.Empty);

                if (!File.Exists(cleanPath))
                {
                    messageManager.Write("File does not exist", job.task.id, true, "error");
                    return;
                }

                string fileContents = File.ReadAllText(cleanPath);

                if (string.IsNullOrEmpty(fileContents))
                {
                    fileContents = string.Empty;
                }

                messageManager.Write(fileContents, job.task.id, true);
            }
            catch (Exception e)
            {
                messageManager.Write(e.ToString(), job.task.id, true, "error");
            }
        }
    }
}
