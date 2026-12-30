using Agent.Interfaces;
using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace Agent.Models
{
    public readonly struct InboundFrame
    {
        public string? Base64Data { get; }
        public bool Exit { get; }

        public InboundFrame(string? base64Data, bool exit)
        {
            Base64Data = base64Data;
            Exit = exit;
        }
    }

    /// <summary>
    /// Shared asynchronous TCP session for SOCKS5 and RPortFwd using Socket, Channel, and ArrayPool.
    /// Guarantees FIFO outbound writes, backpressured reads, single exit notification, and leak-free disposal.
    /// </summary>
    public sealed class ProxySession : IDisposable
    {
        private const int ReceiveBufferSize = 65536;
        private const int InboundChannelCapacity = 256;
        private const int TcpKeepAliveTimeSeconds = 30;
        private const int TcpKeepAliveIntervalSeconds = 10;
        private const int TcpKeepAliveRetryCount = 3;
        private const int HalfCloseIdleTimeoutMs = 5000;

        public int ServerId { get; }

        private readonly DatagramSource _source;
        private readonly IMessageManager _messageManager;
        private readonly Action<int> _onClosed;
        private readonly ILogger? _logger;
        private readonly Channel<InboundFrame> _inboundChannel;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _lifecycleLock = new();

        private Socket? _socket;
        private int _exitSent;
        private int _closedNotified;
        private int _remainingPumps;
        private bool _disposed;
        private bool _connected;
        private bool _hasQueuedData;
        private long _lastReadTicks;

        public ProxySession(
            int serverId,
            DatagramSource source,
            IMessageManager messageManager,
            Action<int> onClosed,
            ILogger? logger = null)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(onClosed);

            ServerId = serverId;
            _source = source;
            _messageManager = messageManager;
            _onClosed = onClosed;
            _logger = logger;
            _lastReadTicks = Environment.TickCount64;

            _inboundChannel = Channel.CreateBounded<InboundFrame>(new BoundedChannelOptions(InboundChannelCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
        }

        public Task EnqueueInboundAsync(string? base64Data, bool exit)
        {
            bool hasData = !string.IsNullOrEmpty(base64Data);
            if (hasData)
            {
                Volatile.Write(ref _hasQueuedData, true);
            }

            if (exit && !Volatile.Read(ref _connected) && !Volatile.Read(ref _hasQueuedData))
            {
                Abort();
                return Task.CompletedTask;
            }

            var frame = new InboundFrame(base64Data, exit);
            if (_inboundChannel.Writer.TryWrite(frame))
            {
                if (exit)
                {
                    _inboundChannel.Writer.TryComplete();
                }

                return Task.CompletedTask;
            }

            return EnqueueInboundSlowAsync(frame);
        }

        public void StartConnect(ConnectionOptions options, TimeSpan connectTimeout)
        {
            ArgumentNullException.ThrowIfNull(options);
            _ = ConnectAndRunAsync(options, connectTimeout);
        }

        public void StartWithSocket(Socket socket)
        {
            ArgumentNullException.ThrowIfNull(socket);

            if (IsCancelledOrDisposed())
            {
                SafeDisposeSocket(socket);
                NotifyClosedOnce();
                TrySendExitOnce(ReadOnlySpan<byte>.Empty);
                DisposeCts();
                return;
            }

            ConfigureSocket(socket);
            bool aborted;
            lock (_lifecycleLock)
            {
                aborted = _disposed || _cts.IsCancellationRequested;
                if (!aborted)
                {
                    _socket = socket;
                    Volatile.Write(ref _connected, true);
                }
            }

            if (aborted)
            {
                SafeDisposeSocket(socket);
                NotifyClosedOnce();
                TrySendExitOnce(ReadOnlySpan<byte>.Empty);
                DisposeCts();
                return;
            }

            StartPumps(socket);
        }

        public void Abort()
        {
            _inboundChannel.Writer.TryComplete();
            Socket? socketToClose;
            lock (_lifecycleLock)
            {
                if (_disposed)
                {
                    return;
                }

                socketToClose = _socket;
                try
                {
                    _cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            TryShutdown(socketToClose, SocketShutdown.Both);
        }

        public void Dispose()
        {
            Abort();
        }

        private async Task EnqueueInboundSlowAsync(InboundFrame frame)
        {
            try
            {
                CancellationToken token = GetTokenSafe();
                await _inboundChannel.Writer.WriteAsync(frame, token).ConfigureAwait(false);
                if (frame.Exit)
                {
                    _inboundChannel.Writer.TryComplete();
                }
            }
            catch (ChannelClosedException)
            {
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async Task ConnectAndRunAsync(ConnectionOptions options, TimeSpan connectTimeout)
        {
            Socket socket = CreateConnectSocket(options);
            try
            {
                CancellationToken sessionToken = GetTokenSafe();
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
                timeoutCts.CancelAfter(connectTimeout);

                if (options.ip is not null)
                {
                    await socket.ConnectAsync(new IPEndPoint(options.ip, options.port), timeoutCts.Token).ConfigureAwait(false);
                }
                else
                {
                    await socket.ConnectAsync(options.host, options.port, timeoutCts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                SafeDisposeSocket(socket);
                ConnectResponseStatus status = MapConnectFailure(ex);
                byte[] reply = ConnectResponse.CreateReply(status);
                NotifyClosedOnce();
                TrySendExitOnce(reply);
                _inboundChannel.Writer.TryComplete();
                DisposeCts();
                return;
            }

            if (IsCancelledOrDisposed())
            {
                SafeDisposeSocket(socket);
                NotifyClosedOnce();
                TrySendExitOnce(ConnectResponse.CreateReply(ConnectResponseStatus.GeneralFailure));
                _inboundChannel.Writer.TryComplete();
                DisposeCts();
                return;
            }

            ConfigureSocket(socket);
            bool aborted;
            lock (_lifecycleLock)
            {
                aborted = _disposed || _cts.IsCancellationRequested;
                if (!aborted)
                {
                    _socket = socket;
                    Volatile.Write(ref _connected, true);
                }
            }

            if (aborted)
            {
                SafeDisposeSocket(socket);
                NotifyClosedOnce();
                TrySendExitOnce(ConnectResponse.CreateReply(ConnectResponseStatus.GeneralFailure));
                _inboundChannel.Writer.TryComplete();
                DisposeCts();
                return;
            }

            byte[] successReply = ConnectResponse.CreateReply(ConnectResponseStatus.Success, socket.LocalEndPoint as IPEndPoint);
            _messageManager.AddDatagram(_source, ServerId, successReply, exit: false);
            StartPumps(socket);
        }

        private static Socket CreateConnectSocket(ConnectionOptions options)
        {
            if (options.ip is not null)
            {
                return new Socket(options.ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            }

            // Dual-stack IPv6 socket automatically handles both IPv6 and IPv4 endpoints when connecting by hostname.
            return new Socket(SocketType.Stream, ProtocolType.Tcp);
        }

        private ConnectResponseStatus MapConnectFailure(Exception ex)
        {
            if (ex is SocketException socketEx)
            {
                return ConnectResponse.FromSocketError(socketEx.SocketErrorCode);
            }

            if (ex is OperationCanceledException && !IsCancelledOrDisposed())
            {
                return ConnectResponseStatus.TTLExpired;
            }

            return ConnectResponseStatus.GeneralFailure;
        }

        private void StartPumps(Socket socket)
        {
            Volatile.Write(ref _remainingPumps, 2);
            Volatile.Write(ref _lastReadTicks, Environment.TickCount64);
            _ = RunReadPumpAsync(socket);
            _ = RunWritePumpAsync(socket);
        }

        private async Task RunReadPumpAsync(Socket socket)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(ReceiveBufferSize);
            try
            {
                CancellationToken token = GetTokenSafe();
                while (!token.IsCancellationRequested)
                {
                    await _messageManager.WaitForBackpressureAsync(_source, ServerId, token).ConfigureAwait(false);
                    int bytesRead = await socket.ReceiveAsync(buffer.AsMemory(0, ReceiveBufferSize), SocketFlags.None, token).ConfigureAwait(false);
                    if (bytesRead <= 0)
                    {
                        break;
                    }

                    Volatile.Write(ref _lastReadTicks, Environment.TickCount64);
                    _messageManager.AddDatagram(_source, ServerId, buffer.AsSpan(0, bytesRead), exit: false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                _logger?.Debug($"[proxy] ReadPump error on session {ServerId}: {ex.Message}");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
                NotifyClosedOnce();
                TrySendExitOnce(ReadOnlySpan<byte>.Empty);
                Abort();
                OnPumpCompleted(socket);
            }
        }

        private async Task RunWritePumpAsync(Socket socket)
        {
            bool gracefulHalfClose = false;
            try
            {
                CancellationToken token = GetTokenSafe();
                await foreach (InboundFrame frame in _inboundChannel.Reader.ReadAllAsync(token).ConfigureAwait(false))
                {
                    if (!string.IsNullOrEmpty(frame.Base64Data))
                    {
                        await SendBase64PayloadAsync(socket, frame.Base64Data, token).ConfigureAwait(false);
                    }

                    if (frame.Exit)
                    {
                        gracefulHalfClose = true;
                        TryShutdown(socket, SocketShutdown.Send);
                        Volatile.Write(ref _lastReadTicks, Environment.TickCount64);
                        _ = MonitorHalfCloseGraceAsync();
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                _logger?.Debug($"[proxy] WritePump error on session {ServerId}: {ex.Message}");
            }
            finally
            {
                if (!gracefulHalfClose)
                {
                    Abort();
                }

                OnPumpCompleted(socket);
            }
        }

        private static async Task SendBase64PayloadAsync(Socket socket, string base64Data, CancellationToken token)
        {
            int maxDecodedLength = ((base64Data.Length * 3) / 4) + 3;
            byte[] rented = ArrayPool<byte>.Shared.Rent(maxDecodedLength);
            try
            {
                if (!Convert.TryFromBase64String(base64Data, rented, out int bytesWritten) || bytesWritten == 0)
                {
                    return;
                }

                ReadOnlyMemory<byte> remaining = rented.AsMemory(0, bytesWritten);
                while (!remaining.IsEmpty)
                {
                    int sent = await socket.SendAsync(remaining, SocketFlags.None, token).ConfigureAwait(false);
                    if (sent <= 0)
                    {
                        break;
                    }

                    remaining = remaining.Slice(sent);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private async Task MonitorHalfCloseGraceAsync()
        {
            try
            {
                CancellationToken token = GetTokenSafe();
                while (!token.IsCancellationRequested)
                {
                    long elapsed = Environment.TickCount64 - Volatile.Read(ref _lastReadTicks);
                    long remaining = HalfCloseIdleTimeoutMs - elapsed;
                    if (remaining <= 0)
                    {
                        Abort();
                        return;
                    }

                    await Task.Delay((int)remaining, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void OnPumpCompleted(Socket socket)
        {
            if (Interlocked.Decrement(ref _remainingPumps) != 0)
            {
                return;
            }

            SafeDisposeSocket(socket);
            DisposeCts();
        }

        private void TrySendExitOnce(ReadOnlySpan<byte> payload)
        {
            if (Interlocked.Exchange(ref _exitSent, 1) == 0)
            {
                _messageManager.AddDatagram(_source, ServerId, payload, exit: true);
            }
        }

        private void NotifyClosedOnce()
        {
            if (Interlocked.Exchange(ref _closedNotified, 1) == 0)
            {
                _onClosed(ServerId);
            }
        }

        private bool IsCancelledOrDisposed()
        {
            lock (_lifecycleLock)
            {
                return _disposed || _cts.IsCancellationRequested;
            }
        }

        private CancellationToken GetTokenSafe()
        {
            lock (_lifecycleLock)
            {
                return _disposed ? new CancellationToken(canceled: true) : _cts.Token;
            }
        }

        private void DisposeCts()
        {
            lock (_lifecycleLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _socket = null;
                _cts.Dispose();
            }
        }

        private static void ConfigureSocket(Socket socket)
        {
            socket.NoDelay = true;
            try
            {
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, TcpKeepAliveTimeSeconds);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, TcpKeepAliveIntervalSeconds);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, TcpKeepAliveRetryCount);
            }
            catch (SocketException)
            {
            }
            catch (PlatformNotSupportedException)
            {
            }
        }

        private static void TryShutdown(Socket? socket, SocketShutdown how)
        {
            if (socket is null)
            {
                return;
            }

            try
            {
                socket.Shutdown(how);
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private static void SafeDisposeSocket(Socket? socket)
        {
            if (socket is null)
            {
                return;
            }

            try
            {
                socket.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
