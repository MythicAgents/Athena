using Agent.Interfaces;
using System.Text.Json.Serialization;
using Agent.Models;
using System.Net;
using portfwd;

namespace Agent
{
    internal sealed class PortfwdOutput
    {
        [JsonPropertyName("action")]
        public string Action { get; set; } = string.Empty;

        [JsonPropertyName("running")]
        public bool Running { get; set; }

        [JsonPropertyName("port")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Port { get; set; }

        [JsonPropertyName("destination")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Destination { get; set; }

        [JsonPropertyName("resolved_ip")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ResolvedIp { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(PortfwdOutput))]
    internal partial class PortfwdJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        private const int MinPort = 1;
        private const int MaxPort = 65535;
        public string Name => "portfwd";
        private readonly object _stateLock = new();
        private readonly IPAddress _bindAddress;
        private IMessageManager messageManager { get; set; }
        private bool running = false;
        private string start_task = String.Empty;
        private int activePort;
        private string activeDestination = String.Empty;
        private string activeResolvedIp = String.Empty;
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

        public Task Execute(ServerJob job)
        {
            PortfwdArgs? args;
            try
            {
                args = WireJson.Deserialize<PortfwdArgs>(job.task.parameters);
            }
            catch (Exception ex)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse parameters: {ex.Message}", "invalid_parameters");
                return Task.CompletedTask;
            }

            if (args is null)
            {
                messageManager.WriteError(job.task.id, "Invalid parameters.", "invalid_parameters");
                return Task.CompletedTask;
            }

            bool isRunning;
            lock (_stateLock)
            {
                isRunning = running;
            }

            string action = (args.action ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(action))
            {
                if (isRunning)
                {
                    StopListener(job.task.id);
                    return Task.CompletedTask;
                }

                StartListener(args, job.task.id);
                return Task.CompletedTask;
            }

            if (action == "stop")
            {
                if (!isRunning)
                {
                    messageManager.WriteError(job.task.id, "Listener is not running.", "not_running");
                    return Task.CompletedTask;
                }

                StopListener(job.task.id);
                return Task.CompletedTask;
            }

            if (action == "start")
            {
                if (isRunning)
                {
                    messageManager.WriteError(job.task.id, "Listener is already running.", "already_running");
                    return Task.CompletedTask;
                }

                StartListener(args, job.task.id);
                return Task.CompletedTask;
            }

            messageManager.WriteError(job.task.id, $"Unknown action '{action}'. Expected 'start' or 'stop'.", "invalid_action");
            return Task.CompletedTask;
        }

        private void StopListener(string taskId)
        {
            TcpForwarderSlim? forwarderToStop;
            string stoppedTaskId;
            PortfwdOutput stopOutput;

            lock (_stateLock)
            {
                if (fwdr is null)
                {
                    running = false;
                    start_task = String.Empty;
                    messageManager.WriteError(taskId, "Listener is not initialized.", "not_initialized");
                    return;
                }

                forwarderToStop = fwdr;
                stoppedTaskId = start_task;
                stopOutput = new PortfwdOutput
                {
                    Action = "stop",
                    Running = false,
                    Port = activePort > 0 ? activePort : null,
                    Destination = string.IsNullOrEmpty(activeDestination) ? null : activeDestination,
                    ResolvedIp = string.IsNullOrEmpty(activeResolvedIp) ? null : activeResolvedIp,
                };

                running = false;
                fwdr = null;
                start_task = String.Empty;
                activePort = 0;
                activeDestination = String.Empty;
                activeResolvedIp = String.Empty;
            }

            try
            {
                forwarderToStop.Stop();
            }
            catch (Exception ex)
            {
                messageManager.WriteError(taskId, $"Error stopping listener: {ex.Message}", "portfwd_stop_error");
                if (!string.IsNullOrEmpty(stoppedTaskId))
                {
                    messageManager.WriteNdJson(
                        stoppedTaskId,
                        new ErrorOutput { Error = $"Error stopping listener: {ex.Message}", Code = "portfwd_stop_error" },
                        StructuredOutputJsonContext.Default.ErrorOutput,
                        completed: true,
                        status: "error");
                }
                return;
            }

            if (!string.IsNullOrEmpty(stoppedTaskId))
            {
                messageManager.WriteNdJson(
                    stoppedTaskId,
                    stopOutput,
                    PortfwdJsonContext.Default.PortfwdOutput,
                    completed: true);
            }

            messageManager.WriteJson(taskId, stopOutput, PortfwdJsonContext.Default.PortfwdOutput);
        }

        private void StartListener(PortfwdArgs args, string taskId)
        {
            if (string.IsNullOrWhiteSpace(args.destination))
            {
                messageManager.WriteError(taskId, "Destination is required (format: host:port).", "missing_destination");
                return;
            }

            string[] destParts = args.destination.Split(':');
            if (destParts.Length != 2 || string.IsNullOrWhiteSpace(destParts[0]) || !int.TryParse(destParts[1], out int port) || port < MinPort || port > MaxPort)
            {
                messageManager.WriteError(taskId, "Failed to parse destination. Expected host:port with a valid port.", "invalid_destination");
                return;
            }

            if (args.port < MinPort || args.port > MaxPort)
            {
                messageManager.WriteError(taskId, "Failed to parse local port. Expected a valid port (1-65535).", "invalid_port");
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
                        messageManager.WriteError(taskId, $"Failed to resolve host: {host}", "dns_error");
                        return;
                    }

                    target = addresses[0];
                }
                catch (Exception ex)
                {
                    messageManager.WriteError(taskId, $"Failed to resolve host: {ex.Message}", "dns_error");
                    return;
                }
            }

            IPEndPoint local = new IPEndPoint(_bindAddress, args.port);
            IPEndPoint remote = new IPEndPoint(target, port);

            lock (_stateLock)
            {
                if (running)
                {
                    messageManager.WriteError(taskId, "Listener is already running.", "already_running");
                    return;
                }

                var forwarder = new TcpForwarderSlim();
                try
                {
                    forwarder.Bind(local);
                }
                catch (Exception ex)
                {
                    forwarder.Stop();
                    messageManager.WriteError(taskId, $"Listener failed: {ex.Message}", "bind_failed");
                    return;
                }

                this.fwdr = forwarder;
                start_task = taskId;
                activePort = args.port;
                activeDestination = args.destination;
                activeResolvedIp = target.ToString();
                running = true;

                messageManager.WriteNdJson(
                    taskId,
                    new PortfwdOutput
                    {
                        Action = "start",
                        Running = true,
                        Port = activePort,
                        Destination = activeDestination,
                        ResolvedIp = activeResolvedIp,
                    },
                    PortfwdJsonContext.Default.PortfwdOutput,
                    MessageManagerExtensions.CreateEventMap("nl", $"Port forward local port {activePort} -> {activeDestination}"),
                    completed: false);

                _ = Task.Run(() =>
                {
                    try
                    {
                        forwarder.AcceptLoop(remote);
                    }
                    catch (Exception ex)
                    {
                        bool wasActive = false;
                        lock (_stateLock)
                        {
                            if (running && ReferenceEquals(this.fwdr, forwarder))
                            {
                                running = false;
                                this.fwdr = null;
                                start_task = String.Empty;
                                activePort = 0;
                                activeDestination = String.Empty;
                                activeResolvedIp = String.Empty;
                                wasActive = true;
                            }
                        }

                        if (wasActive)
                        {
                            try
                            {
                                forwarder.Stop();
                            }
                            catch
                            {
                            }

                            messageManager.WriteNdJson(
                                taskId,
                                new ErrorOutput { Error = $"Listener failed: {ex.Message}", Code = "portfwd_listener_error" },
                                StructuredOutputJsonContext.Default.ErrorOutput,
                                completed: true,
                                status: "error");
                        }
                    }
                });
            }
        }
    }
}
