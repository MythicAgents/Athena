using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    public sealed class TcpLink
    {
        private const int ConnectTimeoutMs = 30_000;

        private readonly IMessageManager _messageManager;
        private readonly ILogger _logger;
        private readonly string _agentId;
        private readonly string _taskId;
        private readonly string _linkId;
        private readonly CancellationTokenSource _unlinkCts = new();
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly TaskCompletionSource<bool> _initialFrameTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private TcpClient? _client;
        private NetworkStream? _stream;
        private volatile bool _unlinked;

        public bool connected { get; private set; }
        public string linked_agent_id { get; set; } = string.Empty;
        [JsonIgnore]
        public string InitialLinkedAgentId { get; private set; } = string.Empty;
        public string Hostname { get; }
        public int Port { get; }

        public TcpLink(
            IMessageManager messageManager,
            ILogger logger,
            TcpLinkArgs args,
            string agentId,
            string taskId,
            string linkId = "")
        {
            ArgumentNullException.ThrowIfNull(args);
            _messageManager = messageManager;
            _logger = logger;
            _agentId = agentId;
            _taskId = taskId;
            _linkId = linkId;
            Hostname = args.EffectiveHost;
            Port = args.port;
        }

        public async Task<EdgeResponse> Link()
        {
            TcpClient? client = null;
            try
            {
                client = new TcpClient();
                // Assign before connecting so CleanupAsync() disposes the socket even
                // when ConnectAsync fails (otherwise the handle leaks).
                _client = client;
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_unlinkCts.Token);
                timeoutCts.CancelAfter(ConnectTimeoutMs);

                await client.ConnectAsync(Hostname, Port, timeoutCts.Token).ConfigureAwait(false);
                NetworkStream stream = client.GetStream();
                _stream = stream;
                connected = true;

                _ = Task.Run(() => ReceiveLoopAsync(stream));

                bool gotInitialFrame = await _initialFrameTcs.Task
                    .WaitAsync(TimeSpan.FromMilliseconds(ConnectTimeoutMs), _unlinkCts.Token)
                    .ConfigureAwait(false);

                if (gotInitialFrame && !_unlinked && !string.IsNullOrEmpty(linked_agent_id))
                {
                    return BuildSuccessResponse();
                }

                await CleanupAsync().ConfigureAwait(false);
                return BuildErrorResponse("Failed to receive valid initial Mythic frame from TCP peer.");
            }
            catch (Exception ex)
            {
                await CleanupAsync().ConfigureAwait(false);
                _logger.Debug($"[tcp] Error in Link: {ex.Message}");
                return BuildErrorResponse(ex.Message);
            }
        }

        public async Task<bool> Unlink()
        {
            _unlinked = true;
            SignalCancel();
            await CleanupAsync().ConfigureAwait(false);
            return true;
        }

        public async Task<bool> ForwardDelegateMessage(DelegateMessage dm)
        {
            NetworkStream? stream = _stream;
            if (_unlinked || !connected || stream is null)
            {
                return false;
            }

            await _writeLock.WaitAsync(_unlinkCts.Token).ConfigureAwait(false);
            try
            {
                if (_unlinked || !connected)
                {
                    return false;
                }

                await TcpFrameCodec.WriteFramedMessageAsync(stream, dm.message, _unlinkCts.Token).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                _logger.Debug($"[tcp] ForwardDelegateMessage error: {ex.Message}");
                connected = false;
                await CleanupAsync().ConfigureAwait(false);
                return false;
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task ReceiveLoopAsync(NetworkStream stream)
        {
            try
            {
                while (!_unlinked && !_unlinkCts.IsCancellationRequested)
                {
                    string? frame = await TcpFrameCodec.ReadFramedMessageAsync(stream, _unlinkCts.Token).ConfigureAwait(false);
                    if (frame is null)
                    {
                        break;
                    }

                    HandleInboundFrame(frame);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or EndOfStreamException or IOException or SocketException or InvalidDataException or ObjectDisposedException)
            {
                _logger.Debug($"[tcp] ReceiveLoop stopped: {ex.Message}");
            }
            finally
            {
                _initialFrameTcs.TrySetResult(false);
                await CleanupAsync().ConfigureAwait(false);
            }
        }

        private void HandleInboundFrame(string frame)
        {
            bool hasUuid = TcpFrameCodec.TryExtractAgentUuid(frame, out string extractedUuid);
            if (string.IsNullOrEmpty(linked_agent_id))
            {
                if (!hasUuid)
                {
                    _initialFrameTcs.TrySetResult(false);
                    return;
                }

                linked_agent_id = extractedUuid;
                InitialLinkedAgentId = extractedUuid;
            }

            // Always forward the initial frame as well: it carries the child's Checkin or get_tasking message.
            string delegateUuid = !string.IsNullOrEmpty(linked_agent_id) ? linked_agent_id : extractedUuid;
            _messageManager.AddDelegateMessage(new DelegateMessage
            {
                c2_profile = "tcp",
                message = frame,
                uuid = delegateUuid,
            });
            _initialFrameTcs.TrySetResult(true);
        }

        private EdgeResponse BuildSuccessResponse()
        {
            string userOutput = JsonSerializer.Serialize(
                new TcpActionOutput
                {
                    Action = "link",
                    Hostname = Hostname,
                    Port = Port,
                    LinkId = _linkId,
                    LinkedAgentId = linked_agent_id,
                    SourceUuid = string.IsNullOrEmpty(_agentId) ? null : _agentId,
                    Success = true,
                },
                TcpJsonContext.Default.TcpActionOutput);

            return new EdgeResponse
            {
                task_id = _taskId,
                user_output = userOutput,
                completed = true,
                edges =
                [
                    new Edge
                    {
                        destination = linked_agent_id,
                        source = _agentId,
                        action = "add",
                        c2_profile = "tcp",
                        metadata = string.Empty,
                    }
                ],
            };
        }

        private EdgeResponse BuildErrorResponse(string message)
        {
            string errorOutput = JsonSerializer.Serialize(
                new ErrorOutput { Error = message, Code = "tcp_link_error" },
                StructuredOutputJsonContext.Default.ErrorOutput);

            return new EdgeResponse
            {
                task_id = _taskId,
                user_output = errorOutput,
                status = "error",
                completed = true,
                edges = [],
            };
        }

        private void SignalCancel()
        {
            try
            {
                if (!_unlinkCts.IsCancellationRequested)
                {
                    _unlinkCts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private Task CleanupAsync()
        {
            connected = false;
            NetworkStream? stream = Interlocked.Exchange(ref _stream, null);
            TcpClient? client = Interlocked.Exchange(ref _client, null);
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

            return Task.CompletedTask;
        }
    }
}
