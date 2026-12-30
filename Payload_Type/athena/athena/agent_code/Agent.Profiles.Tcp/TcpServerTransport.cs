using System.Net;
using System.Net.Sockets;
using Agent.Interfaces;
using Agent.Models;

namespace Agent.Profiles
{
    internal interface ITcpServerTransport : IAsyncDisposable
    {
        bool IsConnected { get; }
        int BoundPort { get; }
        event Func<Task>? ClientConnected;
        event Func<Task>? ClientDisconnected;
        event Func<string, Task>? MessageReceived;
        void Start(CancellationToken ct);
        Task<bool> WaitForConnectionAsync(CancellationToken ct);
        Task<bool> WriteFrameAsync(string base64Message, CancellationToken ct);
    }

    internal sealed class SocketTcpServerTransport : ITcpServerTransport
    {
        private readonly IPAddress _bindAddress;
        private readonly int _requestedPort;
        private readonly int _chunkSize;
        private readonly ILogger _logger;
        private readonly object _stateLock = new();
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        private TcpListener? _listener;
        private TcpClient? _activeClient;
        private NetworkStream? _activeStream;
        private TaskCompletionSource<bool> _connectedTcs = NewConnectedTcs();
        private CancellationTokenSource? _acceptCts;
        private Task? _acceptTask;
        private bool _disposed;

        public bool IsConnected
        {
            get
            {
                lock (_stateLock)
                {
                    return _activeClient is { Connected: true } && _activeStream is not null;
                }
            }
        }

        public int BoundPort { get; private set; }

        public event Func<Task>? ClientConnected;
        public event Func<Task>? ClientDisconnected;
        public event Func<string, Task>? MessageReceived;

        public SocketTcpServerTransport(
            int port,
            bool localhostOnly,
            ILogger logger,
            int chunkSize = TcpFrameCodec.DefaultChunkSize)
        {
            _requestedPort = port;
            _bindAddress = localhostOnly ? IPAddress.Loopback : IPAddress.Any;
            _logger = logger;
            _chunkSize = chunkSize;
        }

        public void Start(CancellationToken ct)
        {
            lock (_stateLock)
            {
                // Only short-circuit when an accept loop is genuinely running: a
                // completed task or a cancelled CTS means the listener is dead and a
                // rapid stop/restart must rebind it.
                if (_disposed || (_acceptCts is { IsCancellationRequested: false } && _acceptTask is { IsCompleted: false }))
                {
                    return;
                }

                // Retire the previous listener synchronously (cancel its accept loop
                // and stop the socket) so an immediate restart cannot rebind while
                // the old socket is still bound — even when the previous accept task
                // has not yet run its cancellation cleanup.
                CancellationTokenSource? previousCts = _acceptCts;
                Task? previousTask = _acceptTask;
                TcpListener? previousListener = _listener;
                _acceptCts = null;
                _acceptTask = null;
                _listener = null;

                CancelSafe(previousCts);
                StopListenerSafe(previousListener);
                if (previousCts is not null)
                {
                    // Dispose only after the retired accept loop observed the
                    // cancellation and unwound.
                    if (previousTask is not null)
                    {
                        _ = previousTask.ContinueWith(_ => previousCts.Dispose(), TaskScheduler.Default);
                    }
                    else
                    {
                        previousCts.Dispose();
                    }
                }

                // Build from locals so the queued accept loop can never observe
                // fields replaced by a later Start().
                CancellationTokenSource acceptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                TcpListener listener = new TcpListener(_bindAddress, _requestedPort);
                listener.Start();
                BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                CancellationToken acceptToken = acceptCts.Token;

                _acceptCts = acceptCts;
                _listener = listener;
                _acceptTask = Task.Run(() => AcceptLoopAsync(listener, acceptToken));
            }
        }

        public async Task<bool> WaitForConnectionAsync(CancellationToken ct)
        {
            Task<bool> waitTask;
            lock (_stateLock)
            {
                if (_activeClient is { Connected: true } && _activeStream is not null)
                {
                    return true;
                }

                waitTask = _connectedTcs.Task;
            }

            try
            {
                return await waitTask.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        public async Task<bool> WriteFrameAsync(string base64Message, CancellationToken ct)
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            TcpClient? client = null;
            try
            {
                NetworkStream? stream;
                lock (_stateLock)
                {
                    client = _activeClient;
                    stream = _activeStream;
                }

                if (client is null || stream is null || !client.Connected)
                {
                    return false;
                }

                await TcpFrameCodec.WriteFramedMessageAsync(stream, base64Message, ct, _chunkSize).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                _logger.Debug($"[tcp] WriteFrameAsync error: {ex.Message}");
                if (client is not null)
                {
                    await DetachClientAsync(client).ConfigureAwait(false);
                }

                return false;
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            TcpListener? listener;
            TcpClient? client;
            NetworkStream? stream;
            CancellationTokenSource? acceptCts;

            lock (_stateLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                listener = _listener;
                _listener = null;
                client = _activeClient;
                _activeClient = null;
                stream = _activeStream;
                _activeStream = null;
                acceptCts = _acceptCts;
                _acceptCts = null;
                _connectedTcs.TrySetResult(false);
            }

            CancelSafe(acceptCts);
            StopListenerSafe(listener);
            DisposeStreamAndClient(stream, client);

            if (_acceptTask is not null)
            {
                try
                {
                    await _acceptTask.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            acceptCts?.Dispose();
            _writeLock.Dispose();
        }

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            using var registration = ct.Register(() => StopListenerSafe(listener));
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    TcpClient client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    try
                    {
                        AttachClient(client, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        DisposeStreamAndClient(null, client);
                        _logger.Debug($"[tcp] Failed to attach client: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                _logger.Debug($"[tcp] Listener stopped: {ex.Message}");
            }
            finally
            {
                StopListenerSafe(listener);
            }
        }

        private void AttachClient(TcpClient client, CancellationToken ct)
        {
            NetworkStream newStream;
            try
            {
                newStream = client.GetStream();
            }
            catch
            {
                DisposeStreamAndClient(null, client);
                return;
            }

            TcpClient? previousClient = null;
            NetworkStream? previousStream = null;
            bool disposed;

            lock (_stateLock)
            {
                disposed = _disposed;
                if (!disposed)
                {
                    previousClient = _activeClient;
                    previousStream = _activeStream;
                    _activeClient = client;
                    _activeStream = newStream;
                    _connectedTcs.TrySetResult(true);
                }
            }

            if (disposed)
            {
                DisposeStreamAndClient(newStream, client);
                return;
            }

            DisposeStreamAndClient(previousStream, previousClient);
            _ = Task.Run(() => ReadClientLoopAsync(client, newStream, ct));
            _ = InvokeAsync(ClientConnected);
        }

        private async Task ReadClientLoopAsync(TcpClient client, NetworkStream stream, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    string? frame = await TcpFrameCodec.ReadFramedMessageAsync(stream, ct).ConfigureAwait(false);
                    if (frame is null)
                    {
                        break;
                    }

                    await InvokeMessageReceivedAsync(frame).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or EndOfStreamException or IOException or SocketException or InvalidDataException or ObjectDisposedException)
            {
                _logger.Debug($"[tcp] Client reader stopped: {ex.Message}");
            }
            finally
            {
                await DetachClientAsync(client).ConfigureAwait(false);
            }
        }

        private async Task DetachClientAsync(TcpClient client)
        {
            NetworkStream? stream = null;
            bool detached = false;
            lock (_stateLock)
            {
                if (ReferenceEquals(_activeClient, client))
                {
                    stream = _activeStream;
                    _activeClient = null;
                    _activeStream = null;
                    _connectedTcs = NewConnectedTcs();
                    detached = true;
                }
            }

            DisposeStreamAndClient(stream, client);
            if (detached)
            {
                await InvokeAsync(ClientDisconnected).ConfigureAwait(false);
            }
        }

        private async Task InvokeAsync(Func<Task>? handler)
        {
            if (handler is null)
            {
                return;
            }

            try
            {
                await handler().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Debug($"[tcp] Transport event error: {ex.Message}");
            }
        }

        private async Task InvokeMessageReceivedAsync(string frame)
        {
            Func<string, Task>? handler = MessageReceived;
            if (handler is null)
            {
                return;
            }

            try
            {
                await handler(frame).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Debug($"[tcp] MessageReceived handler error: {ex.Message}");
            }
        }

        private static TaskCompletionSource<bool> NewConnectedTcs() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static void CancelSafe(CancellationTokenSource? cts)
        {
            try
            {
                cts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private static void StopListenerSafe(TcpListener? listener)
        {
            try
            {
                listener?.Stop();
            }
            catch
            {
            }
        }

        private static void DisposeStreamAndClient(NetworkStream? stream, TcpClient? client)
        {
            try
            {
                stream?.Dispose();
            }
            catch
            {
            }

            try
            {
                client?.Dispose();
            }
            catch
            {
            }
        }
    }
}
