using Agent.Interfaces;
using Agent.Models;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Agent
{
    internal sealed class RportfwdListener : IDisposable
    {
        public int Port { get; }

        private readonly TcpListener _listener;
        private readonly IMessageManager _messageManager;
        private readonly ILogger _logger;
        private readonly Func<int> _allocateId;
        private readonly ConcurrentDictionary<int, ProxySession> _globalSessions;
        private readonly ConcurrentDictionary<int, ProxySession> _childSessions = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly object _stateLock = new();
        private int _stopped;

        public RportfwdListener(
            int port,
            IMessageManager messageManager,
            ILogger logger,
            Func<int> allocateId,
            ConcurrentDictionary<int, ProxySession> globalSessions)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(logger);
            ArgumentNullException.ThrowIfNull(allocateId);
            ArgumentNullException.ThrowIfNull(globalSessions);

            Port = port;
            _messageManager = messageManager;
            _logger = logger;
            _allocateId = allocateId;
            _globalSessions = globalSessions;
            _listener = BindListener(port);
        }

        public void StartAcceptLoop()
        {
            _ = AcceptLoopAsync();
        }

        public void Stop()
        {
            List<ProxySession> sessionsToAbort = new();
            lock (_stateLock)
            {
                if (_stopped != 0)
                {
                    return;
                }

                Volatile.Write(ref _stopped, 1);
                foreach (var kvp in _childSessions)
                {
                    if (_childSessions.TryRemove(kvp.Key, out ProxySession? session))
                    {
                        _globalSessions.TryRemove(kvp.Key, out _);
                        sessionsToAbort.Add(session);
                    }
                }
            }

            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                _listener.Stop();
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }

            foreach (ProxySession session in sessionsToAbort)
            {
                session.Abort();
            }
        }

        public void Dispose()
        {
            Stop();
            _cts.Dispose();
        }

        private static TcpListener BindListener(int port)
        {
            if (Socket.OSSupportsIPv6)
            {
                try
                {
                    TcpListener dualMode = TcpListener.Create(port);
                    dualMode.Start();
                    return dualMode;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressFamilyNotSupported)
                {
                }
            }

            var ipv4Only = new TcpListener(IPAddress.Any, port);
            ipv4Only.Start();
            return ipv4Only;
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.Token.IsCancellationRequested)
                {
                    Socket clientSocket = await _listener.AcceptSocketAsync(_cts.Token).ConfigureAwait(false);
                    RegisterAcceptedClient(clientSocket);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException ex)
            {
                if (Volatile.Read(ref _stopped) == 0)
                {
                    _logger.Debug($"[rportfwd] Accept error on port {Port}: {ex.Message}");
                }
            }
        }

        private void RegisterAcceptedClient(Socket clientSocket)
        {
            if (Volatile.Read(ref _stopped) != 0)
            {
                clientSocket.Dispose();
                return;
            }

            int connectionId = _allocateId();
            var session = new ProxySession(connectionId, DatagramSource.RPortFwd, _messageManager, OnChildClosed, _logger);

            bool registered = false;
            lock (_stateLock)
            {
                if (Volatile.Read(ref _stopped) == 0 && _globalSessions.TryAdd(connectionId, session))
                {
                    _childSessions[connectionId] = session;
                    registered = true;
                }
            }

            if (!registered)
            {
                clientSocket.Dispose();
                session.Dispose();
                return;
            }

            // Emit initial open notification before reading so Mythic creates the remote connection first.
            _messageManager.AddDatagram(DatagramSource.RPortFwd, connectionId, ReadOnlySpan<byte>.Empty, exit: false);
            session.StartWithSocket(clientSocket);
        }

        private void OnChildClosed(int connectionId)
        {
            _childSessions.TryRemove(connectionId, out _);
            _globalSessions.TryRemove(connectionId, out _);
        }
    }
}
