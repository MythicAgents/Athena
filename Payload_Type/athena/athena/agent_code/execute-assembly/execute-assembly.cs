using Agent.Interfaces;
using Agent.Models;
using System.Text.Json;
using Agent.Utilities;
using System.Security.Principal;

namespace Agent
{
    public class Plugin : IPlugin
    {
        public string Name => "execute-assembly";
        private IMessageManager messageManager { get; set; }
        private ConsoleApplicationExecutor? cae;
        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            if (this.cae is not null && this.cae.IsRunning())
            {
                messageManager.Write("Task is already running", job.task.id, true, "error");
                return Task.CompletedTask;
            }

            ExecuteAssemblyArgs? args;
            try
            {
                args = JsonSerializer.Deserialize<ExecuteAssemblyArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.Write($"Failed to parse arguments: {e.Message}", job.task.id, true, "error");
                return Task.CompletedTask;
            }

            if (args is null || !args.Validate())
            {
                messageManager.Write("Missing Assembly Bytes", job.task.id, true, "error");
                return Task.CompletedTask;
            }

            if (messageManager.StdIsBusy())
            {
                messageManager.Write("Something already has StdOut captured", job.task.id, true, "error");
                return Task.CompletedTask;
            }

            byte[] asmBytes = Misc.Base64DecodeToByteArray(args.asm);
            if (asmBytes.Length == 0)
            {
                messageManager.Write("Invalid base64 assembly bytes.", job.task.id, true, "error");
                return Task.CompletedTask;
            }

            cae = new ConsoleApplicationExecutor(asmBytes, Misc.SplitCommandLine(args.arguments), job.task.id, messageManager);
            cae.Execute();
            return Task.CompletedTask;
        }
    }
}
