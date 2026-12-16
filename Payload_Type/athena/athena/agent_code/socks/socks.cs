using Agent.Interfaces;
using Agent.Models;
using System.Collections.Concurrent;

namespace Agent
{
    public class Plugin : IPlugin, IProxyPlugin
    {
        private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);

        public string Name => "socks";
        public TimeSpan ConnectTimeout { get; set; } = DefaultConnectTimeout;

        private readonly IMessageManager _messageManager;
        private readonly ILogger _logger;
        private readonly ConcurrentDictionary<int, ProxySession> _connections = new();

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
            return Task.CompletedTask;
        }

        public Task HandleDatagram(ServerDatagram sm)
        {
            if (sm is null)
            {
                return Task.CompletedTask;
            }

            if (_connections.TryGetValue(sm.server_id, out ProxySession? existing))
            {
                return existing.EnqueueInboundAsync(sm.data, sm.exit);
            }

            if (sm.exit)
            {
                return Task.CompletedTask;
            }

            StartNewSession(sm);
            return Task.CompletedTask;
        }

        private void StartNewSession(ServerDatagram sm)
        {
            if (!ConnectionOptions.TryParseFromBase64(sm.data, sm.server_id, out ConnectionOptions? options, out ConnectResponseStatus errorStatus)
                || options is null)
            {
                SendConnectFailure(sm.server_id, errorStatus);
                return;
            }

            var session = new ProxySession(sm.server_id, DatagramSource.Socks5, _messageManager, OnSessionClosed, _logger);
            if (!_connections.TryAdd(sm.server_id, session))
            {
                session.Dispose();
                return;
            }

            session.StartConnect(options, ConnectTimeout);
        }

        private void SendConnectFailure(int serverId, ConnectResponseStatus status)
        {
            byte[] reply = ConnectResponse.CreateReply(status);
            _messageManager.AddDatagram(DatagramSource.Socks5, serverId, reply, exit: true);
        }

        private void OnSessionClosed(int serverId)
        {
            _connections.TryRemove(serverId, out _);
        }
    }
}
