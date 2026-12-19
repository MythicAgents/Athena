using Agent.Interfaces;
using System.Text.Json;
using Agent.Models;
using System.Net.Sockets;
using System.Net;
using Agent.Utilities;
using port_bender;

namespace Agent
{
    public class Plugin : IPlugin
    {
        private const int MinPort = 1;
        private const int MaxPort = 65535;
        public string Name => "port-bender";
        private readonly IPAddress _bindAddress;
        private IMessageManager messageManager { get; set; }
        private bool running = false;
        private string start_task = String.Empty;
        private TcpForwarderSlim? fwdr;
        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
            : this(messageManager, IPAddress.Any)
        {
        }

        internal Plugin(IMessageManager messageManager, IPAddress bindAddress)
        {
            this.messageManager = messageManager;
            this._bindAddress = bindAddress;
        }

        public async Task Execute(ServerJob job)
        {
            PortBenderArgs? args;
            try
            {
                args = WireJson.Deserialize<PortBenderArgs>(job.task.parameters);
            }
            catch (Exception ex)
            {
                messageManager.WriteLine($"Failed to parse parameters: {ex.Message}", job.task.id, true, "error");
                return;
            }

            if (args is null)
            {
                messageManager.WriteLine("Invalid parameters.", job.task.id, true, "error");
                return;
            }

            if (running)
            {
                if (fwdr is null)
                {
                    running = false;
                    messageManager.WriteLine("Listener is not initialized.", job.task.id, true, "error");
                    return;
                }

                running = false;
                try
                {
                    fwdr.Stop();
                }
                catch (Exception ex)
                {
                    messageManager.WriteLine($"Error stopping listener: {ex.Message}", job.task.id, true, "error");
                }

                messageManager.WriteLine("Listener Stopped.", start_task, true);
                messageManager.WriteLine("Listener Stopped.", job.task.id, true);
                return;
            }

            if (string.IsNullOrWhiteSpace(args.destination))
            {
                messageManager.WriteLine("Destination is required (format: host:port).", job.task.id, true, "error");
                return;
            }

            string[] destParts = args.destination.Split(':');
            if (destParts.Length != 2 || string.IsNullOrWhiteSpace(destParts[0]) || !int.TryParse(destParts[1], out int port) || port < MinPort || port > MaxPort)
            {
                messageManager.WriteLine("Failed to parse destination. Expected host:port with a valid port.", job.task.id, true, "error");
                return;
            }

            if (args.port < MinPort || args.port > MaxPort)
            {
                messageManager.WriteLine("Failed to parse local port. Expected a valid port (1-65535).", job.task.id, true, "error");
                return;
            }

            string host = destParts[0];

            if (!IPAddress.TryParse(host, out IPAddress? target))
            {
                try
                {
                    var addresses = Dns.GetHostAddresses(host);
                    if (addresses.Length == 0)
                    {
                        messageManager.WriteLine($"Failed to resolve host: {host}", job.task.id, true, "error");
                        return;
                    }

                    target = addresses[0];
                }
                catch (Exception ex)
                {
                    messageManager.WriteLine($"Failed to resolve host: {ex.Message}", job.task.id, true, "error");
                    return;
                }
            }

            IPEndPoint local = new IPEndPoint(_bindAddress, args.port);
            IPEndPoint remote = new IPEndPoint(target, port);

            var forwarder = new TcpForwarderSlim();
            try
            {
                forwarder.Bind(local);
            }
            catch (Exception ex)
            {
                forwarder.Stop();
                messageManager.WriteLine($"Listener failed: {ex.Message}", job.task.id, true, "error");
                return;
            }

            this.fwdr = forwarder;
            start_task = job.task.id;
            running = true;

            _ = Task.Run(() =>
            {
                try
                {
                    forwarder.AcceptLoop(remote);
                }
                catch (Exception ex)
                {
                    if (running)
                    {
                        running = false;
                        messageManager.WriteLine($"Listener failed: {ex.Message}", start_task, true, "error");
                    }
                }
            });

            messageManager.WriteLine("Started Listener.", job.task.id, true);
        }
    }
}
