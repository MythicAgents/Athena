using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Collections.Concurrent;
using System.Text.Json.Serialization;

namespace Agent
{
    internal sealed class RportfwdActionOutput
    {
        [JsonPropertyName("action")]
        public string Action { get; set; } = string.Empty;

        [JsonPropertyName("lport")]
        public int Lport { get; set; }

        [JsonPropertyName("rhost")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Rhost { get; set; }

        [JsonPropertyName("rport")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Rport { get; set; }

        [JsonPropertyName("started")]
        public bool Started { get; set; }
    }

    internal sealed class RportfwdListenerOutput
    {
        [JsonPropertyName("lport")]
        public int Lport { get; set; }

        [JsonPropertyName("active")]
        public bool Active { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(RportfwdActionOutput))]
    [JsonSerializable(typeof(List<RportfwdListenerOutput>))]
    internal partial class RportfwdJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin, IProxyPlugin
    {
        private const int MinPort = 1;
        private const int MaxPort = 65535;

        public string Name => "rportfwd";

        private readonly IMessageManager _messageManager;
        private readonly ILogger _logger;
        private readonly ConcurrentDictionary<int, RportfwdListener> _listeners = new();
        private readonly ConcurrentDictionary<int, ProxySession> _sessions = new();
        private int _nextConnectionId;

        public Plugin(
            IMessageManager messageManager,
            IAgentConfig config,
            ILogger logger,
            ITokenManager tokenManager,
            ISpawner spawner,
            IPythonManager pythonManager)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(logger);

            _messageManager = messageManager;
            _logger = logger;
        }

        public Task Execute(ServerJob job)
        {
            ArgumentNullException.ThrowIfNull(job);

            Dictionary<string, string> parameters = Misc.ConvertJsonStringToDict(job.task.parameters);
            string action = parameters.TryGetValue("action", out string? rawAction) && !string.IsNullOrWhiteSpace(rawAction)
                ? rawAction.Trim()
                : "start";

            if (string.Equals(action, "list", StringComparison.OrdinalIgnoreCase))
            {
                HandleList(job.task.id);
                return Task.CompletedTask;
            }

            if (!parameters.TryGetValue("lport", out string? lportStr)
                || !int.TryParse(lportStr, out int port)
                || port < MinPort
                || port > MaxPort)
            {
                ReturnError($"Invalid port. Expected an integer between {MinPort} and {MaxPort}.", job.task.id, "invalid_port");
                return Task.CompletedTask;
            }

            if (string.Equals(action, "stop", StringComparison.OrdinalIgnoreCase))
            {
                HandleStop(port, job.task.id);
                return Task.CompletedTask;
            }

            if (string.Equals(action, "start", StringComparison.OrdinalIgnoreCase))
            {
                string? rhost = parameters.TryGetValue("rhost", out string? rawRhost) && !string.IsNullOrWhiteSpace(rawRhost)
                    ? rawRhost.Trim()
                    : null;
                int? rport = parameters.TryGetValue("rport", out string? rawRport) && int.TryParse(rawRport, out int parsedRport)
                    ? parsedRport
                    : null;

                HandleStart(port, rhost, rport, job.task.id);
                return Task.CompletedTask;
            }

            ReturnError($"Unknown action '{action}'. Expected 'start', 'stop', or 'list'.", job.task.id, "invalid_action");
            return Task.CompletedTask;
        }

        public Task HandleDatagram(ServerDatagram sm)
        {
            if (sm is null || !_sessions.TryGetValue(sm.server_id, out ProxySession? session))
            {
                return Task.CompletedTask;
            }

            return session.EnqueueInboundAsync(sm.data, sm.exit);
        }

        private void HandleList(string taskId)
        {
            List<RportfwdListenerOutput> listeners = _listeners.Keys
                .OrderBy(p => p)
                .Select(p => new RportfwdListenerOutput
                {
                    Lport = p,
                    Active = true,
                })
                .ToList();

            _messageManager.WriteJson(taskId, listeners, RportfwdJsonContext.Default.ListRportfwdListenerOutput);
        }

        private void HandleStart(int port, string? rhost, int? rport, string taskId)
        {
            if (_listeners.ContainsKey(port))
            {
                ReturnError("Port in use.", taskId, "port_in_use");
                return;
            }

            RportfwdListener listener;
            try
            {
                listener = new RportfwdListener(port, _messageManager, _logger, AllocateConnectionId, _sessions);
            }
            catch (Exception ex)
            {
                ReturnError($"Failed to bind port {port}: {ex.Message}", taskId, "bind_failed");
                return;
            }

            if (!_listeners.TryAdd(port, listener))
            {
                listener.Dispose();
                ReturnError("Port in use.", taskId, "port_in_use");
                return;
            }

            listener.StartAcceptLoop();
            string eventMsg = !string.IsNullOrEmpty(rhost) && rport.HasValue
                ? $"Reverse port forward port {port} -> {rhost}:{rport}"
                : $"Reverse port forward listening on port {port}";
            _messageManager.WriteJson(
                taskId,
                new RportfwdActionOutput
                {
                    Action = "start",
                    Lport = port,
                    Rhost = rhost,
                    Rport = rport,
                    Started = true,
                },
                RportfwdJsonContext.Default.RportfwdActionOutput,
                MessageManagerExtensions.CreateEventMap("nl", eventMsg));
        }

        private void HandleStop(int port, string taskId)
        {
            if (!_listeners.TryRemove(port, out RportfwdListener? listener))
            {
                ReturnError($"Not listening on port {port}.", taskId, "not_listening");
                return;
            }

            listener.Dispose();
            _messageManager.WriteJson(
                taskId,
                new RportfwdActionOutput
                {
                    Action = "stop",
                    Lport = port,
                    Started = false,
                },
                RportfwdJsonContext.Default.RportfwdActionOutput);
        }

        private int AllocateConnectionId()
        {
            while (true)
            {
                int id = Interlocked.Increment(ref _nextConnectionId) & int.MaxValue;
                if (id != 0 && !_sessions.ContainsKey(id))
                {
                    return id;
                }
            }
        }

        private void ReturnError(string message, string taskId, string code)
        {
            _messageManager.WriteError(taskId, message, code);
        }
    }
}
