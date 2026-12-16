using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Collections.Concurrent;

namespace Agent
{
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
            if (!parameters.TryGetValue("lport", out string? lportStr)
                || !int.TryParse(lportStr, out int port)
                || port < MinPort
                || port > MaxPort)
            {
                ReturnError($"Invalid port. Expected an integer between {MinPort} and {MaxPort}.", job.task.id);
                return Task.CompletedTask;
            }

            string action = parameters.TryGetValue("action", out string? rawAction) && !string.IsNullOrWhiteSpace(rawAction)
                ? rawAction.Trim()
                : "start";

            if (string.Equals(action, "stop", StringComparison.OrdinalIgnoreCase))
            {
                HandleStop(port, job.task.id);
                return Task.CompletedTask;
            }

            if (string.Equals(action, "start", StringComparison.OrdinalIgnoreCase))
            {
                HandleStart(port, job.task.id);
                return Task.CompletedTask;
            }

            ReturnError($"Unknown action '{action}'. Expected 'start' or 'stop'.", job.task.id);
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

        private void HandleStart(int port, string taskId)
        {
            if (_listeners.ContainsKey(port))
            {
                ReturnError("Port in use.", taskId);
                return;
            }

            RportfwdListener listener;
            try
            {
                listener = new RportfwdListener(port, _messageManager, _logger, AllocateConnectionId, _sessions);
            }
            catch (Exception ex)
            {
                ReturnError($"Failed to bind port {port}: {ex.Message}", taskId);
                return;
            }

            if (!_listeners.TryAdd(port, listener))
            {
                listener.Dispose();
                ReturnError("Port in use.", taskId);
                return;
            }

            listener.StartAcceptLoop();
            _messageManager.AddTaskResponse(new TaskResponse
            {
                task_id = taskId,
                user_output = "Listening.",
                completed = true
            });
        }

        private void HandleStop(int port, string taskId)
        {
            if (!_listeners.TryRemove(port, out RportfwdListener? listener))
            {
                ReturnError($"Not listening on port {port}.", taskId);
                return;
            }

            listener.Dispose();
            _messageManager.AddTaskResponse(new TaskResponse
            {
                task_id = taskId,
                user_output = $"Stopped listening on port {port}.",
                completed = true
            });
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

        private void ReturnError(string message, string taskId)
        {
            _messageManager.AddTaskResponse(new TaskResponse
            {
                task_id = taskId,
                user_output = message,
                status = "error",
                completed = true
            });
        }
    }
}
