using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using Renci.SshNet;
using System.Collections.Concurrent;
using System.Text;

namespace Agent
{
    internal interface ISshSession : IDisposable
    {
        bool IsConnected { get; }
        event Action<byte[]>? DataReceived;
        event Action<Exception>? ErrorOccurred;
        void Connect();
        void OpenShell();
        void Write(string text);
        void WriteByte(byte value);
    }

    internal sealed class SshClientSession : ISshSession
    {
        private const uint DefaultColumns = 80;
        private const uint DefaultRows = 30;

        private readonly SshClient _client;
        private readonly PrivateKeyFile? _keyFile;
        private ShellStream? _stream;

        public SshClientSession(ConnectionInfo connectionInfo, PrivateKeyFile? keyFile)
        {
            _client = new SshClient(connectionInfo);
            _client.HostKeyReceived += (_, e) => e.CanTrust = true;
            _keyFile = keyFile;
        }

        public bool IsConnected => _client.IsConnected;
        public event Action<byte[]>? DataReceived;
        public event Action<Exception>? ErrorOccurred;

        public void Connect() => _client.Connect();

        public void OpenShell()
        {
            _stream = _client.CreateShellStream(string.Empty, DefaultColumns, DefaultRows, 0, 0, 0);
            _stream.DataReceived += (_, e) => DataReceived?.Invoke(e.Data);
            _stream.ErrorOccurred += (_, e) => ErrorOccurred?.Invoke(e.Exception);
        }

        public void Write(string text) => _stream?.Write(text);

        public void WriteByte(byte value) => _stream?.WriteByte(value);

        public void Dispose()
        {
            try { _stream?.Close(); } catch { }
            try { _stream?.Dispose(); } catch { }
            try
            {
                if (_client.IsConnected)
                {
                    _client.Disconnect();
                }
            }
            catch { }
            try { _client.Dispose(); } catch { }
            try { _keyFile?.Dispose(); } catch { }
        }
    }

    public class Plugin : IInteractivePlugin
    {
        private const int DefaultSshPort = 22;
        private const int MinPort = 1;
        private const int MaxPort = 65535;

        private static readonly Dictionary<InteractiveMessageType, byte> ControlKeyBytes = new()
        {
            [InteractiveMessageType.Escape] = 0x1B,
            [InteractiveMessageType.CtrlA] = 0x01,
            [InteractiveMessageType.CtrlB] = 0x02,
            [InteractiveMessageType.CtrlC] = 0x03,
            [InteractiveMessageType.CtrlD] = 0x04,
            [InteractiveMessageType.CtrlE] = 0x05,
            [InteractiveMessageType.CtrlF] = 0x06,
            [InteractiveMessageType.CtrlG] = 0x07,
            [InteractiveMessageType.Backspace] = 0x08,
            [InteractiveMessageType.Tab] = 0x09,
            [InteractiveMessageType.CtrlK] = 0x0B,
            [InteractiveMessageType.CtrlL] = 0x0C,
            [InteractiveMessageType.CtrlN] = 0x0E,
            [InteractiveMessageType.CtrlP] = 0x10,
            [InteractiveMessageType.CtrlQ] = 0x11,
            [InteractiveMessageType.CtrlR] = 0x12,
            [InteractiveMessageType.CtrlS] = 0x13,
            [InteractiveMessageType.CtrlU] = 0x15,
            [InteractiveMessageType.CtrlW] = 0x17,
            [InteractiveMessageType.CtrlY] = 0x19,
            [InteractiveMessageType.CtrlZ] = 0x1A,
        };

        private readonly Func<ConnectionInfo, PrivateKeyFile?, ISshSession> _sessionFactory;
        private readonly ConcurrentDictionary<string, ISshSession> sessions = new();

        public string Name => "ssh";
        private IMessageManager messageManager { get; }
        private ILogger? logger { get; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
            : this(messageManager, (ci, keyFile) => new SshClientSession(ci, keyFile))
        {
            this.logger = logger;
        }

        internal Plugin(IMessageManager messageManager, Func<ConnectionInfo, PrivateKeyFile?, ISshSession> sessionFactory)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(sessionFactory);
            this.messageManager = messageManager;
            this._sessionFactory = sessionFactory;
        }

        public async Task Execute(ServerJob job)
        {
            SshArgs? args;
            try
            {
                args = WireJson.Deserialize<SshArgs>(job.task.parameters);
            }
            catch (Exception ex)
            {
                SendErrorResponse(job.task.id, $"Failed to parse parameters: {ex.Message}");
                return;
            }

            if (args is null ||
                string.IsNullOrEmpty(args.username) ||
                string.IsNullOrEmpty(args.hostname) ||
                (string.IsNullOrEmpty(args.password) && string.IsNullOrEmpty(args.keypath)))
            {
                SendErrorResponse(job.task.id, "Invalid parameters. Hostname, username, and either password or keypath are required.");
                return;
            }

            await Connect(args, job.task.id);
        }

        private Task Connect(SshArgs args, string task_id)
        {
            var (host, port) = ParseHostAndPort(args.hostname);

            ConnectionInfo ci;
            PrivateKeyFile? keyFile = null;
            try
            {
                if (!string.IsNullOrEmpty(args.keypath))
                {
                    (ci, keyFile) = ConnectWithKey(host, port, args);
                }
                else
                {
                    ci = ConnectWithUsernamePass(host, port, args);
                }
            }
            catch (Exception ex)
            {
                keyFile?.Dispose();
                SendErrorResponse(task_id, ex.ToString());
                return Task.CompletedTask;
            }

            ISshSession session = _sessionFactory(ci, keyFile);
            try
            {
                session.Connect();
            }
            catch (Exception e)
            {
                session.Dispose();
                SendErrorResponse(task_id, e.ToString());
                return Task.CompletedTask;
            }

            if (!session.IsConnected)
            {
                session.Dispose();
                SendErrorResponse(task_id, "Failed to connect to host.");
                return Task.CompletedTask;
            }

            try
            {
                session.DataReceived += data =>
                {
                    messageManager.AddInteractMessage(new InteractMessage
                    {
                        data = Misc.Base64Encode(Encoding.ASCII.GetString(data)),
                        task_id = task_id,
                        message_type = InteractiveMessageType.Output,
                    });
                };
                session.ErrorOccurred += ex =>
                {
                    messageManager.AddInteractMessage(new InteractMessage
                    {
                        data = Misc.Base64Encode(ex.ToString()),
                        task_id = task_id,
                        message_type = InteractiveMessageType.Error,
                    });
                };
                session.OpenShell();

                if (!sessions.TryAdd(task_id, session))
                {
                    session.Dispose();
                    SendErrorResponse(task_id, "Session already exists for this task.");
                    return Task.CompletedTask;
                }

                messageManager.WriteEvent(task_id, "nc", $"SSH {args.username}@{args.hostname}", host);
            }
            catch (Exception e)
            {
                session.Dispose();
                SendErrorResponse(task_id, e.ToString());
            }

            return Task.CompletedTask;
        }

        private void SendErrorResponse(string task_id, string message)
        {
            messageManager.Write(message, task_id, true, "error");
        }

        internal static (string Host, int Port) ParseHostAndPort(string host)
        {
            if (host.StartsWith('['))
            {
                int closeBracket = host.IndexOf(']');
                if (closeBracket > 1)
                {
                    string ipv6Host = host.Substring(1, closeBracket - 1);
                    if (closeBracket + 2 < host.Length &&
                        host[closeBracket + 1] == ':' &&
                        int.TryParse(host.Substring(closeBracket + 2), out int bracketPort) &&
                        bracketPort >= MinPort &&
                        bracketPort <= MaxPort)
                    {
                        return (ipv6Host, bracketPort);
                    }

                    return (ipv6Host, DefaultSshPort);
                }
            }

            int colonIndex = host.LastIndexOf(':');
            if (colonIndex > 0 &&
                host.IndexOf(':') == colonIndex &&
                colonIndex < host.Length - 1 &&
                int.TryParse(host.Substring(colonIndex + 1), out int parsedPort) &&
                parsedPort >= MinPort &&
                parsedPort <= MaxPort)
            {
                return (host.Substring(0, colonIndex), parsedPort);
            }

            return (host, DefaultSshPort);
        }

        private static (ConnectionInfo Info, PrivateKeyFile KeyFile) ConnectWithKey(string host, int port, SshArgs args)
        {
            string expandedKeyPath = PathHelper.ExpandPath(args.keypath);
            PrivateKeyFile pk = !string.IsNullOrEmpty(args.password)
                ? new PrivateKeyFile(expandedKeyPath, args.password)
                : new PrivateKeyFile(expandedKeyPath);

            AuthenticationMethod am = new PrivateKeyAuthenticationMethod(args.username, new[] { pk });
            return (new ConnectionInfo(host, port, args.username, am), pk);
        }

        private static ConnectionInfo ConnectWithUsernamePass(string host, int port, SshArgs args)
        {
            var authenticationMethod = new PasswordAuthenticationMethod(args.username, args.password);
            return new ConnectionInfo(host, port, args.username, authenticationMethod);
        }

        public void Interact(InteractMessage message)
        {
            if (message.message_type == InteractiveMessageType.Exit)
            {
                if (sessions.TryRemove(message.task_id, out var exitingSession))
                {
                    exitingSession.Dispose();
                }

                messageManager.AddInteractMessage(new InteractMessage
                {
                    task_id = message.task_id,
                    data = Misc.Base64Encode("Session exited."),
                    message_type = InteractiveMessageType.Exit,
                });
                messageManager.WriteComplete(message.task_id);
                return;
            }

            if (!sessions.TryGetValue(message.task_id, out var session))
            {
                messageManager.AddInteractMessage(new InteractMessage
                {
                    task_id = message.task_id,
                    data = Misc.Base64Encode("Session exited."),
                    message_type = InteractiveMessageType.Exit,
                });
                return;
            }

            try
            {
                if (message.message_type == InteractiveMessageType.Input)
                {
                    session.Write(Misc.Base64Decode(message.data));
                    return;
                }

                if (ControlKeyBytes.TryGetValue(message.message_type, out byte controlByte))
                {
                    session.WriteByte(controlByte);
                }
            }
            catch
            {
            }
        }
    }
}
