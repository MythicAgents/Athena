using Agent.Interfaces;
using Agent.Utilities;
using System.Text.Json;
using Agent.Models;
using Agent.Profiles.Smb;
using System.Collections.Concurrent;
using System.Text;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using H.Pipes;
using H.Pipes.AccessControl;
using H.Pipes.Args;

namespace Agent.Profiles
{
    public class SmbProfile : IProfile
    {
        public string Name => "smb";
        private IAgentConfig agentConfig { get; set; }
        private ICryptoManager crypt { get; set; }
        private IMessageManager messageManager { get; set; }
        private ILogger logger { get; set; }
        private string pipeName = SmbProfileConfig.Default.PipeName;
        private ConcurrentDictionary<string, StringBuilder> partialMessages = new ConcurrentDictionary<string, StringBuilder>();
        private IPipeServer<SmbMessage> serverPipe { get; set; }
        private ManualResetEventSlim checkinAvailable = new ManualResetEventSlim(false);
        private ManualResetEvent onClientConnectedSignal = new ManualResetEvent(false);
        public bool HasBeaconFailed { get; private set; }
        public event EventHandler<TaskingReceivedArgs> SetTaskingReceived;
        public event EventHandler<MessageReceivedArgs> SetMessageReceived;
        private CheckinResponse cir;

        private const int IDLE_POLL_MS = 1000;
        private const int RETRY_DELAY_MS = 50;
        private const int CHECKIN_TIMEOUT_MS = 60000;
        private const int MaxPartialMessageChars = 16 * 1024 * 1024;
        private const int MaxConcurrentPartialMessages = 1024;
        private int checkinTimeoutMs = CHECKIN_TIMEOUT_MS;
        private readonly object partialLock = new object();
        private readonly object _ctsLock = new object();
        private bool checkedin = false;
        private volatile bool connected = false;
        private int currentAttempt = 0;
        private int maxAttempts = 10;
        private CancellationTokenSource cancellationTokenSource { get; set; } = new CancellationTokenSource();
        public SmbProfile(IAgentConfig config, ICryptoManager crypto, ILogger logger, IMessageManager messageManager)
            : this(config, crypto, logger, messageManager, SmbProfileConfig.Default)
        {
        }

        internal SmbProfile(IAgentConfig config, ICryptoManager crypto, ILogger logger, IMessageManager messageManager, SmbProfileConfig profileConfig)
        {
            ArgumentNullException.ThrowIfNull(profileConfig);

            this.agentConfig = config;
            this.crypt = crypto;
            this.logger = logger;
            this.messageManager = messageManager;
            this.pipeName = profileConfig.PipeName;

            InitializePipeServer();
        }

        internal SmbProfile(IAgentConfig config, ICryptoManager crypto, ILogger logger, IMessageManager messageManager, IPipeServer<SmbMessage> serverPipe, int checkinTimeoutMs = CHECKIN_TIMEOUT_MS)
        {
            this.agentConfig = config;
            this.crypt = crypto;
            this.logger = logger;
            this.messageManager = messageManager;
            this.serverPipe = serverPipe;
            this.checkinTimeoutMs = checkinTimeoutMs;

            SubscribePipeEvents();
        }

        private void InitializePipeServer()
        {
            var pipeServer = new PipeServer<SmbMessage>(this.pipeName);
            if (OperatingSystem.IsWindows())
            {
#pragma warning disable CA1416
                var pipeSec = new PipeSecurity();
                pipeSec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
                pipeServer.SetPipeSecurity(pipeSec);
#pragma warning restore CA1416
            }

            this.serverPipe = pipeServer;
            SubscribePipeEvents();
        }

        private void SubscribePipeEvents()
        {
            this.serverPipe.ClientConnected += async (o, args) => await OnClientConnection();
            this.serverPipe.ClientDisconnected += async (o, args) => await OnClientDisconnect();
            this.serverPipe.MessageReceived += async (sender, args) => await OnMessageReceive(args);
            this.serverPipe.StartAsync(GetCancellationToken());
        }

        public async Task<CheckinResponse> Checkin(Checkin checkin)
        {
            this.checkedin = false;
            this.checkinAvailable.Reset();
            //Write our checkin message to the pipe
            await this.Send(JsonSerializer.Serialize(checkin, CheckinJsonContext.Default.Checkin));

            //Wait for a checkin response message
            try
            {
                if (!checkinAvailable.Wait(this.checkinTimeoutMs, GetCancellationToken()) || this.cir is null)
                {
                    return new CheckinResponse() { status = "failed" };
                }
            }
            catch (OperationCanceledException)
            {
                return new CheckinResponse() { status = "failed" };
            }

            //We got a checkin response, so let's finish the checkin process
            this.checkedin = true;
            return this.cir;
        }

        public async Task StartBeacon()
        {
            this.HasBeaconFailed = false;
            this.currentAttempt = 0;
            CancellationToken beaconToken = ResetCancellationTokenSourceIfCanceled(out bool restarted);
            if (restarted)
            {
                _ = this.serverPipe.StartAsync(beaconToken);
            }

            this.checkedin = true;
            //Main beacon loop handled here (reuse existing CTS so serverPipe stays bound to it)
            while (!beaconToken.IsCancellationRequested)
            {
                if (this.agentConfig.killDate <= DateTime.Now)
                {
                    this.StopBeacon();
                    break;
                }

                //Check if we have something to send.
                if (this.messageManager.GetPendingOutboundPayload() is not null)
                {
                    try
                    {
                        await Task.Delay(RETRY_DELAY_MS, beaconToken);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
                else if (!this.messageManager.HasResponses())
                {
                    try
                    {
                        await this.messageManager.WaitForResponsesAsync(TimeSpan.FromMilliseconds(IDLE_POLL_MS), beaconToken);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    continue;
                }

                try
                {
                    string payload = this.messageManager.GetPendingOutboundPayload() ?? messageManager.GetAgentResponseString();
                    this.messageManager.SetPendingOutboundPayload(payload);
                    bool sent = await this.Send(payload);
                    if (sent)
                    {
                        this.messageManager.SetPendingOutboundPayload(null);
                        this.currentAttempt = 0;
                    }
                    else
                    {
                        this.currentAttempt++;
                    }
                }
                catch (Exception e)
                {
                    this.logger.Debug($"[smb] Beacon error: {e.Message}");
                    this.currentAttempt++;
                }

                if (this.currentAttempt >= this.maxAttempts)
                {
                    this.HasBeaconFailed = true;
                    CancelBeaconToken();
                }
            }
        }
        internal async Task<bool> Send(string json)
        {
            CancellationToken ct = GetCancellationToken();
            if (!connected)
            {
                int signaled = WaitHandle.WaitAny(new[] { onClientConnectedSignal, ct.WaitHandle });
                if (signaled != 0)
                {
                    return false;
                }
            }

            try
            {
                json = this.crypt.Encrypt(json);
                if (string.IsNullOrEmpty(json))
                {
                    return false;
                }

                SmbMessage sm = new SmbMessage()
                {
                    guid = Guid.NewGuid().ToString(),
                    final = false,
                    message_type = "chunked_message",
                    agent_guid = agentConfig.uuid,
                };

                List<string> parts = json.SplitByLength(4000).ToList();

                for (int i = 0; i < parts.Count; i++)
                {
                    sm.delegate_message = parts[i];
                    sm.final = (i == parts.Count - 1);
                    await this.serverPipe.WriteAsync(sm, ct);
                }

                return true;
            }
            catch (Exception e)
            {
                this.logger.Debug($"[smb] Send error: {e.Message}");
                this.connected = false;
                onClientConnectedSignal.Reset();
                return false;
            }
        }

        public bool StopBeacon()
        {
            CancelBeaconToken();
            return true;
        }

        private CancellationToken GetCancellationToken()
        {
            lock (_ctsLock)
            {
                return this.cancellationTokenSource.Token;
            }
        }

        private CancellationToken ResetCancellationTokenSourceIfCanceled(out bool restarted)
        {
            lock (_ctsLock)
            {
                if (this.cancellationTokenSource.IsCancellationRequested)
                {
                    this.cancellationTokenSource = new CancellationTokenSource();
                    restarted = true;
                }
                else
                {
                    restarted = false;
                }

                return this.cancellationTokenSource.Token;
            }
        }

        private void CancelBeaconToken()
        {
            lock (_ctsLock)
            {
                try
                {
                    this.cancellationTokenSource.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private async Task SendSuccess()
        {
            //Indicate the server that we're done processing the message and it can send the next one (if it's there)
            SmbMessage sm = new SmbMessage()
            {
                guid = Guid.NewGuid().ToString(),
                message_type = "success",
                final = true,
                delegate_message = String.Empty,
                agent_guid = agentConfig.uuid,
            };

            await this.serverPipe.WriteAsync(sm);
        }

        private async Task OnMessageReceive(ConnectionMessageEventArgs<SmbMessage> args)
        {
            //Event handler for new messages
            try
            {
                if (args?.Message is null || args.Message.message_type == "success" || string.IsNullOrEmpty(args.Message.guid))
                {
                    return;
                }

                string? completeMessage = null;
                lock (partialLock)
                {
                    if (!this.partialMessages.TryGetValue(args.Message.guid, out StringBuilder? sb))
                    {
                        if (this.partialMessages.Count >= MaxConcurrentPartialMessages)
                        {
                            this.logger.Debug("[smb] Dropping chunked message: max concurrent partial messages exceeded.");
                            return;
                        }

                        sb = new StringBuilder();
                        this.partialMessages[args.Message.guid] = sb;
                    }

                    string chunk = args.Message.delegate_message ?? string.Empty;
                    if (sb.Length + chunk.Length > MaxPartialMessageChars)
                    {
                        this.partialMessages.TryRemove(args.Message.guid, out _);
                        this.logger.Debug("[smb] Dropping chunked message: max partial message size exceeded.");
                        return;
                    }

                    sb.Append(chunk);

                    if (args.Message.final)
                    {
                        completeMessage = sb.ToString();
                        this.partialMessages.TryRemove(args.Message.guid, out _);
                    }
                }

                if (completeMessage is not null)
                {
                    this.OnMessageReceiveComplete(completeMessage);
                }

                await this.SendSuccess();
            }
            catch (Exception e)
            {
                this.logger.Debug($"[smb] OnMessageReceive error: {e.Message}");
            }
        }

        private async Task OnClientConnection()
        {
            onClientConnectedSignal.Set();
            this.connected = true;
            await this.SendUpdate();
        }

        private Task OnClientDisconnect()
        {
            this.connected = false;
            onClientConnectedSignal.Reset();
            lock (partialLock)
            {
                this.partialMessages.Clear();
            }
            return Task.CompletedTask;
        }

        private void OnMessageReceiveComplete(string message)
        {
            try
            {
                string decrypted = this.crypt.Decrypt(message);
                if (string.IsNullOrEmpty(decrypted))
                {
                    return;
                }

                //If we haven't checked in yet, the only message this can really be is a checkin.
                if (!checkedin)
                {
                    cir = JsonSerializer.Deserialize(decrypted, CheckinResponseJsonContext.Default.CheckinResponse);
                    checkinAvailable.Set();
                    return;
                }

                //If we make it to here, it's a tasking response
                GetTaskingResponse? gtr = JsonSerializer.Deserialize(decrypted, GetTaskingResponseJsonContext.Default.GetTaskingResponse);
                if (gtr == null)
                {
                    return;
                }
                TaskingReceivedArgs tra = new TaskingReceivedArgs(gtr);
                this.SetTaskingReceived?.Invoke(this, tra);
            }
            catch (Exception e)
            {
                this.logger.Debug($"[smb] OnMessageReceiveComplete error: {e.Message}");
            }
        }
        private async Task SendUpdate()
        {
            SmbMessage sm = new SmbMessage()
            {
                guid = Guid.NewGuid().ToString(),
                final = true,
                message_type = "success",
                delegate_message = "",
                agent_guid = this.agentConfig.uuid
            };

            await this.serverPipe.WriteAsync(sm);
        }
    }
}
