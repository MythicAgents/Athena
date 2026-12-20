using Agent.Interfaces;
using Agent.Models;
using farmer;

namespace Agent
{
    public class Plugin : IPlugin
    {
        public string Name => "ntlm-capture";
        private readonly object _stateLock = new();
        private FarmerServer? farm;
        private IMessageManager messageManager { get; set; }
        private ILogger logger { get; set; }
        private bool running = false;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.logger = logger;
        }

        public Task Execute(ServerJob job)
        {
            FarmerArgs? args;
            try
            {
                args = WireJson.Deserialize<FarmerArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (args is null)
            {
                messageManager.WriteError(job.task.id, "Invalid parameters.", "invalid_arguments");
                return Task.CompletedTask;
            }

            FarmerServer? serverToStop = null;
            int stoppedPort = 0;

            lock (_stateLock)
            {
                if (!running)
                {
                    FarmerServer? newServer = null;
                    try
                    {
                        newServer = new FarmerServer(this.logger, messageManager, job.task.id, () => OnServerStopped(newServer!));
                        newServer.Initialize(args.port);
                        farm = newServer;
                        running = true;
                        messageManager.WriteNdJson(
                            job.task.id,
                            new FarmerEventOutput { Event = "started", Port = newServer.ListeningPort },
                            FarmerJsonContext.Default.FarmerEventOutput);
                    }
                    catch (Exception e)
                    {
                        newServer?.Stop();
                        farm = null;
                        running = false;
                        messageManager.WriteError(job.task.id, $"Failed to start: {e.Message}", "farmer_start_error");
                    }

                    return Task.CompletedTask;
                }

                if (farm is null)
                {
                    running = false;
                    messageManager.WriteError(job.task.id, "Farmer is not initialized.", "not_initialized");
                    return Task.CompletedTask;
                }

                serverToStop = farm;
                stoppedPort = serverToStop.ListeningPort;
                farm = null;
                running = false;
            }

            serverToStop.Stop();
            messageManager.WriteNdJson(
                job.task.id,
                new FarmerEventOutput { Event = "stopped", Port = stoppedPort },
                FarmerJsonContext.Default.FarmerEventOutput);
            messageManager.WriteComplete(job.task.id);

            return Task.CompletedTask;
        }

        private void OnServerStopped(FarmerServer stoppedServer)
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(farm, stoppedServer))
                {
                    farm = null;
                    running = false;
                }
            }
        }
    }
}
