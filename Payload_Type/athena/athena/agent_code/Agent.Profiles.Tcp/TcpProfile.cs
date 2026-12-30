using System.Net.Sockets;
using System.Text.Json;
using Agent.Interfaces;
using Agent.Models;

namespace Agent.Profiles
{
    public class TcpProfile : IProfile
    {
        private const int IdlePollMs = 1000;
        private const int RetryDelayMs = 50;
        private const int DefaultCheckinTimeoutMs = 60_000;
        private const int DefaultMaxAttempts = 10;

        public string Name => "tcp";
        internal int BoundPort => _transport.BoundPort;

        private readonly IAgentConfig _agentConfig;
        private readonly ICryptoManager _crypt;
        private readonly ILogger _logger;
        private readonly IMessageManager _messageManager;
        private readonly ITcpServerTransport _transport;
        private readonly int _checkinTimeoutMs;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly object _ctsLock = new();

        private TaskCompletionSource<CheckinResponse> _checkinTcs = NewCheckinTcs();
        private volatile bool _checkedIn;
        private int _currentAttempt;
        private CancellationTokenSource _cancellationTokenSource = new();

        public bool HasBeaconFailed { get; private set; }
        public event EventHandler<TaskingReceivedArgs>? SetTaskingReceived;

        public TcpProfile(IAgentConfig config, ICryptoManager crypto, ILogger logger, IMessageManager messageManager)
            : this(config, crypto, logger, messageManager, TcpProfileConfig.Default)
        {
        }

        internal TcpProfile(
            IAgentConfig config,
            ICryptoManager crypto,
            ILogger logger,
            IMessageManager messageManager,
            TcpProfileConfig profileConfig,
            ITcpServerTransport? transport = null,
            int checkinTimeoutMs = DefaultCheckinTimeoutMs)
        {
            ArgumentNullException.ThrowIfNull(profileConfig);

            _agentConfig = config;
            _crypt = crypto;
            _logger = logger;
            _messageManager = messageManager;
            _checkinTimeoutMs = checkinTimeoutMs;
            _transport = transport ?? new SocketTcpServerTransport(profileConfig.Port, profileConfig.LocalhostOnly, logger);

            _transport.ClientConnected += OnClientConnectedAsync;
            _transport.ClientDisconnected += OnClientDisconnectedAsync;
            _transport.MessageReceived += OnMessageReceivedAsync;
        }

        public async Task<CheckinResponse> Checkin(Checkin checkin)
        {
            _checkedIn = false;
            _checkinTcs = NewCheckinTcs();

            // The listener is bound lazily here (not in the constructor) so inactive
            // profiles built by ContainerBuilder never occupy the port.
            if (!TryStartTransport())
            {
                return new CheckinResponse { status = "failed" };
            }

            string payload = JsonSerializer.Serialize(checkin, CheckinJsonContext.Default.Checkin);
            if (!await SendAsync(payload))
            {
                return new CheckinResponse { status = "failed" };
            }

            try
            {
                return await _checkinTcs.Task.WaitAsync(
                    TimeSpan.FromMilliseconds(_checkinTimeoutMs),
                    GetCancellationToken());
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                return new CheckinResponse { status = "failed" };
            }
        }

        public async Task StartBeacon()
        {
            HasBeaconFailed = false;
            _currentAttempt = 0;
            CancellationToken beaconToken = ResetCancellationTokenSourceIfCanceled();

            if (!TryStartTransport())
            {
                // Binding failed (port conflict, etc.): surface as a profile failure
                // so AthenaCore fails over instead of spinning.
                HasBeaconFailed = true;
                return;
            }

            _checkedIn = true;
            while (!beaconToken.IsCancellationRequested)
            {
                if (_agentConfig.killDate <= DateTime.Now)
                {
                    StopBeacon();
                    break;
                }

                (bool shouldContinue, bool readyToSend) = await WaitBeforeBeaconTickAsync();
                if (!shouldContinue)
                {
                    break;
                }

                if (readyToSend)
                {
                    await ExecuteBeaconTickAsync();
                }
            }
        }

        public bool StopBeacon()
        {
            CancelBeaconToken();
            return true;
        }

        internal async Task<bool> SendAsync(string json)
        {
            CancellationToken ct = GetCancellationToken();
            if (!_transport.IsConnected && !await _transport.WaitForConnectionAsync(ct))
            {
                return false;
            }

            string encrypted = _crypt.Encrypt(json);
            if (string.IsNullOrEmpty(encrypted))
            {
                return false;
            }

            return await _transport.WriteFrameAsync(encrypted, ct);
        }

        private async Task OnClientConnectedAsync()
        {
            if (!_checkedIn)
            {
                return;
            }

            // Emit an immediate frame on re-link so the new parent extracts our callback UUID and adds the edge.
            await _sendLock.WaitAsync(GetCancellationToken()).ConfigureAwait(false);
            try
            {
                string? payload = _messageManager.GetPendingOutboundPayload() ?? _messageManager.GetAgentResponseString();
                _messageManager.SetPendingOutboundPayload(payload);
                if (await SendAsync(payload).ConfigureAwait(false))
                {
                    _messageManager.SetPendingOutboundPayload(null);
                    _currentAttempt = 0;
                }
            }
            catch (Exception ex)
            {
                _logger.Debug($"[tcp] Re-link greeting error: {ex.Message}");
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private Task OnClientDisconnectedAsync() => Task.CompletedTask;

        private Task OnMessageReceivedAsync(string encryptedFrame)
        {
            try
            {
                string decrypted = _crypt.Decrypt(encryptedFrame);
                if (string.IsNullOrEmpty(decrypted))
                {
                    return Task.CompletedTask;
                }

                if (!_checkedIn)
                {
                    CheckinResponse? response = JsonSerializer.Deserialize(decrypted, CheckinResponseJsonContext.Default.CheckinResponse);
                    if (response is not null)
                    {
                        _checkedIn = true;
                        _checkinTcs.TrySetResult(response);
                    }

                    return Task.CompletedTask;
                }

                GetTaskingResponse? gtr = JsonSerializer.Deserialize(decrypted, GetTaskingResponseJsonContext.Default.GetTaskingResponse);
                if (gtr is not null)
                {
                    SetTaskingReceived?.Invoke(this, new TaskingReceivedArgs(gtr));
                }
            }
            catch (Exception ex)
            {
                _logger.Debug($"[tcp] OnMessageReceived error: {ex.Message}");
            }

            return Task.CompletedTask;
        }

        private async Task<(bool ShouldContinue, bool ReadyToSend)> WaitBeforeBeaconTickAsync()
        {
            CancellationToken ct = GetCancellationToken();
            try
            {
                if (_messageManager.GetPendingOutboundPayload() is not null)
                {
                    await Task.Delay(RetryDelayMs, ct);
                    return (true, true);
                }

                if (_messageManager.HasResponses())
                {
                    return (true, true);
                }

                await _messageManager.WaitForResponsesAsync(TimeSpan.FromMilliseconds(IdlePollMs), ct);
                return (true, false);
            }
            catch (OperationCanceledException)
            {
                return (false, false);
            }
        }

        private async Task ExecuteBeaconTickAsync()
        {
            try
            {
                await _sendLock.WaitAsync(GetCancellationToken());
                try
                {
                    string payload = _messageManager.GetPendingOutboundPayload() ?? _messageManager.GetAgentResponseString();
                    _messageManager.SetPendingOutboundPayload(payload);
                    if (await SendAsync(payload))
                    {
                        _messageManager.SetPendingOutboundPayload(null);
                        _currentAttempt = 0;
                    }
                    else
                    {
                        RecordBeaconFailure();
                    }
                }
                finally
                {
                    _sendLock.Release();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.Debug($"[tcp] Beacon error: {ex.Message}");
                RecordBeaconFailure();
            }
        }

        private void RecordBeaconFailure()
        {
            _currentAttempt++;
            if (_currentAttempt >= DefaultMaxAttempts)
            {
                HasBeaconFailed = true;
                CancelBeaconToken();
            }
        }

        private bool TryStartTransport()
        {
            try
            {
                _transport.Start(GetCancellationToken());
                return true;
            }
            catch (SocketException ex)
            {
                _logger.Debug($"[tcp] Failed to start TCP listener: {ex.Message}");
                return false;
            }
        }

        private CancellationToken GetCancellationToken()
        {
            lock (_ctsLock)
            {
                return _cancellationTokenSource.Token;
            }
        }

        private CancellationToken ResetCancellationTokenSourceIfCanceled()
        {
            lock (_ctsLock)
            {
                if (_cancellationTokenSource.IsCancellationRequested)
                {
                    _cancellationTokenSource = new CancellationTokenSource();
                }

                return _cancellationTokenSource.Token;
            }
        }

        private void CancelBeaconToken()
        {
            lock (_ctsLock)
            {
                try
                {
                    _cancellationTokenSource.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private static TaskCompletionSource<CheckinResponse> NewCheckinTcs() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
