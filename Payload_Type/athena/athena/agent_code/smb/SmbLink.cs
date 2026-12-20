using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using H.Pipes;
using H.Pipes.Args;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agent
{
    public class SmbLink
    {
        private const int PIPE_OPERATION_TIMEOUT_MS = 30_000;

        private PipeClient<SmbMessage>? clientPipe;
        public bool connected { get; set; }
        private string task_id { get; set; }
        private string link_id { get; set; }
        private SmbLinkArgs args { get; set; }
        private string agent_id { get; set; }
        public string linked_agent_id { get; set; } = string.Empty;
        [JsonIgnore]
        public string InitialLinkedAgentId { get; private set; } = string.Empty;
        public string Hostname => args?.hostname ?? string.Empty;
        public string Pipename => args?.pipename ?? string.Empty;
        private readonly AutoResetEvent messageSuccess = new AutoResetEvent(false);
        private readonly CancellationTokenSource unlinkCts = new CancellationTokenSource();
        private readonly ConcurrentDictionary<string, StringBuilder> partialMessages = new ConcurrentDictionary<string, StringBuilder>();
        private volatile bool unlinked;
        IMessageManager messageManager { get; set; }
        ILogger logger { get; set; }

        public SmbLink(IMessageManager messageManager, ILogger logger, SmbLinkArgs args, string agent_id, string task_id, string link_id = "")
        {
            this.agent_id = agent_id;
            this.messageManager = messageManager;
            this.logger = logger;
            this.task_id = task_id;
            this.link_id = link_id;
            this.args = args;
        }

        public async Task<EdgeResponse> Link()
        {
            try
            {
                if (this.clientPipe == null || !this.connected)
                {
                    var pipe = new PipeClient<SmbMessage>(args.pipename, args.hostname)
                    {
                        AutoReconnect = false,
                    };
                    pipe.MessageReceived += HandleMessageReceived;
                    pipe.Connected += HandleConnected;
                    pipe.Disconnected += HandleDisconnected;
                    this.clientPipe = pipe;

                    using var connectTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(this.unlinkCts.Token);
                    connectTimeoutCts.CancelAfter(PIPE_OPERATION_TIMEOUT_MS);
                    await pipe.ConnectAsync(connectTimeoutCts.Token);

                    if (pipe.IsConnected && !this.unlinked)
                    {
                        this.connected = true;

                        // Wait for the agent to provide its UUID
                        int signaled = WaitHandle.WaitAny(
                            new[] { messageSuccess, this.unlinkCts.Token.WaitHandle },
                            PIPE_OPERATION_TIMEOUT_MS);

                        if (signaled == 0 && !this.unlinked && !string.IsNullOrEmpty(this.linked_agent_id))
                        {
                            string userOutput = JsonSerializer.Serialize(
                                new SmbActionOutput
                                {
                                    Action = "link",
                                    Hostname = this.Hostname,
                                    Pipename = this.Pipename,
                                    LinkId = this.link_id,
                                    LinkedAgentId = this.linked_agent_id,
                                    SourceUuid = string.IsNullOrEmpty(this.agent_id) ? null : this.agent_id,
                                    Success = true,
                                },
                                SmbJsonContext.Default.SmbActionOutput);

                            return new EdgeResponse
                            {
                                task_id = task_id,
                                user_output = userOutput,
                                completed = true,
                                edges = new List<Edge>
                                {
                                    new Edge
                                    {
                                        destination = this.linked_agent_id, // Downstream UUID
                                        source = this.agent_id,            // Current Agent UUID
                                        action = "add",
                                        c2_profile = "smb",
                                        metadata = string.Empty
                                    }
                                }
                            };
                        }

                        await CleanupPipeAsync();
                    }
                }
            }
            catch (Exception e)
            {
                await CleanupPipeAsync();
                logger.Debug($"[smb] Error in Link: {e.Message}");

                string errorOutput = JsonSerializer.Serialize(
                    new ErrorOutput { Error = e.Message, Code = "smb_link_error" },
                    StructuredOutputJsonContext.Default.ErrorOutput);

                return new EdgeResponse
                {
                    task_id = task_id,
                    user_output = errorOutput,
                    status = "error",
                    completed = true,
                    edges = new List<Edge>()
                };
            }

            // Return a failure response if the link couldn't be established
            string failureOutput = JsonSerializer.Serialize(
                new ErrorOutput { Error = "Failed to establish link with pipe", Code = "smb_link_error" },
                StructuredOutputJsonContext.Default.ErrorOutput);

            return new EdgeResponse
            {
                task_id = task_id,
                user_output = failureOutput,
                status = "error",
                completed = true,
                edges = new List<Edge>()
            };
        }

        private async void HandleMessageReceived(object? sender, ConnectionMessageEventArgs<SmbMessage?> args)
        {
            await OnMessageReceive(args);
        }

        private void HandleConnected(object? sender, ConnectionEventArgs<SmbMessage> args)
        {
            if (!this.unlinked)
            {
                this.connected = true;
            }
        }

        private void HandleDisconnected(object? sender, ConnectionEventArgs<SmbMessage> args)
        {
            this.connected = false;
            SignalCancellation();
        }

        private Task OnMessageReceive(ConnectionMessageEventArgs<SmbMessage?> args)
        {
            if (this.unlinked || args?.Message is null)
            {
                return Task.CompletedTask;
            }

            try
            {
                // Ensure `linked_agent_id` is initialized
                if (string.IsNullOrEmpty(linked_agent_id) && !string.IsNullOrEmpty(args.Message.agent_guid))
                {
                    linked_agent_id = args.Message.agent_guid;
                    if (string.IsNullOrEmpty(InitialLinkedAgentId))
                    {
                        InitialLinkedAgentId = args.Message.agent_guid;
                    }
                }

                switch (args.Message.message_type)
                {
                    case "success":
                        messageSuccess.Set();
                        break;

                    default:
                        // Process messages for "checkin" or other cases
                        var messageBuilder = this.partialMessages.GetOrAdd(args.Message.guid, _ => new StringBuilder());
                        messageBuilder.Append(args.Message.delegate_message);

                        if (args.Message.final)
                        {
                            var dm = new DelegateMessage
                            {
                                c2_profile = "smb",
                                message = messageBuilder.ToString(),
                                uuid = args.Message.agent_guid,
                            };

                            this.messageManager.AddDelegateMessage(dm);
                            this.partialMessages.TryRemove(args.Message.guid, out _);
                            messageSuccess.Set();
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                logger.Debug($"[smb] OnMessageReceive error: {ex.Message}");
            }

            return Task.CompletedTask;
        }

        // Unlink from the named pipe
        public async Task<bool> Unlink()
        {
            this.unlinked = true;
            SignalCancellation();
            await CleanupPipeAsync();
            return true;
        }

        private void SignalCancellation()
        {
            try
            {
                if (!this.unlinkCts.IsCancellationRequested)
                {
                    this.unlinkCts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async Task CleanupPipeAsync()
        {
            this.connected = false;
            var pipe = Interlocked.Exchange(ref this.clientPipe, null);
            try
            {
                if (pipe is not null)
                {
                    pipe.MessageReceived -= HandleMessageReceived;
                    pipe.Connected -= HandleConnected;
                    pipe.Disconnected -= HandleDisconnected;
                    pipe.AutoReconnect = false;

                    try
                    {
                        await pipe.DisconnectAsync();
                    }
                    catch (Exception ex)
                    {
                        logger.Debug($"[smb] DisconnectAsync error: {ex.Message}");
                    }
                    finally
                    {
                        try
                        {
                            await pipe.DisposeAsync();
                        }
                        catch (Exception ex)
                        {
                            logger.Debug($"[smb] DisposeAsync error: {ex.Message}");
                        }
                    }
                }
            }
            finally
            {
                this.connected = false;
                this.partialMessages.Clear();
            }
        }

        public async Task<bool> ForwardDelegateMessage(DelegateMessage dm)
        {
            var pipe = this.clientPipe;
            if (this.unlinked || !this.connected || pipe is null)
            {
                return false;
            }

            try
            {
                // Precompute parts for efficiency
                var parts = dm.message.SplitByLength(4000).ToList();

                // Create the base SmbMessage with common fields
                var baseMessage = new SmbMessage
                {
                    guid = Guid.NewGuid().ToString(),
                    message_type = "chunked_message",
                    agent_guid = agent_id
                };

                for (int i = 0; i < parts.Count; i++)
                {
                    if (this.unlinked || !this.connected)
                    {
                        return false;
                    }

                    // Clone the base message and update unique fields
                    var sm = new SmbMessage
                    {
                        guid = baseMessage.guid,
                        message_type = baseMessage.message_type,
                        agent_guid = baseMessage.agent_guid,
                        delegate_message = parts[i],
                        final = i == parts.Count - 1
                    };

                    await pipe.WriteAsync(sm, this.unlinkCts.Token);

                    // Ensure the message was successfully processed
                    int signaled = WaitHandle.WaitAny(
                        new[] { messageSuccess, this.unlinkCts.Token.WaitHandle },
                        PIPE_OPERATION_TIMEOUT_MS);
                    if (signaled != 0)
                    {
                        return false;
                    }
                }

                return true;
            }
            catch (Exception e)
            {
                logger.Debug($"[smb] ForwardDelegateMessage error: {e.Message}");
                return false;
            }
        }
    }
}
