using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using farmer;
using System.Text.Json;

namespace Agent
{
    public class Plugin : IPlugin
    {
        public string Name => "farmer";
        //public static IMessageManager messageManager { get; set; }
        private FarmerServer? farm;
        private IMessageManager messageManager { get; set; }
        private ILogger logger { get; set; }
        private bool running = false;
        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.logger = logger;
            //Plugin.messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            FarmerArgs? args;
            try
            {
                args = JsonSerializer.Deserialize<FarmerArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.Write($"Failed to parse arguments: {e.Message}", job.task.id, true, "error");
                return Task.CompletedTask;
            }

            if (args is null)
            {
                messageManager.Write("Invalid parameters.", job.task.id, true, "error");
                return Task.CompletedTask;
            }

            if (!running)
            {
                try
                {
                    farm = new FarmerServer(this.logger, messageManager, job.task.id);

                    farm.Initialize(args.port);
                    messageManager.Write($"Started farmer on port: {args.port}", job.task.id, false);
                    this.running = true;
                }
                catch (Exception e)
                {
                    messageManager.Write($"Failed to start: {e}", job.task.id, true, "error");
                    this.running = false;
                }
            }
            else
            {
                if (farm is null)
                {
                    messageManager.Write("Farmer is not initialized.", job.task.id, true, "error");
                    this.running = false;
                    return Task.CompletedTask;
                }

                farm.Stop();
                this.running = false;
                messageManager.Write("Farmer stopped.", job.task.id, true);
            }

            return Task.CompletedTask;
        }
    }
}
