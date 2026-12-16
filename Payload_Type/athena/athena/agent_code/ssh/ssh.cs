using Renci.SshNet;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Agent
{
    public class Plugin : IInteractivePlugin
    {
        private const int DefaultSshPort = 22;
        private const int MinPort = 1;
        private const int MaxPort = 65535;
        private const byte EscapeKeyByte = 0x1B;

        public string Name => "ssh";
        private readonly ConcurrentDictionary<string, (SshClient Client, ShellStream Stream, PrivateKeyFile? KeyFile)> sessions = new();
        private IMessageManager messageManager { get; set; }
        private ILogger logger { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.logger = logger;
        }
        public async Task Execute(ServerJob job)
        {
            SshArgs? args;
            try
            {
                args = JsonSerializer.Deserialize<SshArgs>(job.task.parameters);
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

            await this.Connect(args, job.task.id);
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
                    (ci, keyFile) = this.ConnectWithKey(host, port, args);
                }
                else
                {
                    ci = this.ConnectWithUsernamePass(host, port, args);
                }
            }
            catch (Exception ex)
            {
                keyFile?.Dispose();
                SendErrorResponse(task_id, ex.ToString());
                return Task.CompletedTask;
            }

            SshClient sshClient = new SshClient(ci);
            sshClient.HostKeyReceived += (sender, e) =>
            {
                e.CanTrust = true;
            };

            try
            {
                sshClient.Connect();
            }
            catch (Exception e)
            {
                sshClient.Dispose();
                keyFile?.Dispose();
                SendErrorResponse(task_id, e.ToString());
                return Task.CompletedTask;
            }

            if (!sshClient.IsConnected)
            {
                sshClient.Dispose();
                keyFile?.Dispose();
                SendErrorResponse(task_id, "Failed to connect to host.");
                return Task.CompletedTask;
            }

            try
            {
                var stream = sshClient.CreateShellStream("", 80, 30, 0, 0, 0);
                stream.DataReceived += (sender, e) =>
                {
                    messageManager.AddInteractMessage(new InteractMessage()
                    {
                        data = Misc.Base64Encode(System.Text.Encoding.ASCII.GetString(e.Data)),
                        task_id = task_id,
                        message_type = InteractiveMessageType.Output
                    });
                };
                stream.ErrorOccurred += (sender, e) =>
                {
                    messageManager.AddInteractMessage(new InteractMessage()
                    {
                        data = Misc.Base64Encode(e.Exception.ToString()),
                        task_id = task_id,
                        message_type = InteractiveMessageType.Error
                    });
                };

                if (!sessions.TryAdd(task_id, (sshClient, stream, keyFile)))
                {
                    DisposeSession(sshClient, stream, keyFile);
                    SendErrorResponse(task_id, "Session already exists for this task.");
                }
            }
            catch (Exception e)
            {
                sshClient.Dispose();
                keyFile?.Dispose();
                SendErrorResponse(task_id, e.ToString());
            }

            return Task.CompletedTask;
        }

        private void SendErrorResponse(string task_id, string message)
        {
            this.messageManager.AddTaskResponse(new TaskResponse
            {
                task_id = task_id,
                user_output = message,
                status = "error",
                completed = true,
            });
        }

        private static (string Host, int Port) ParseHostAndPort(string host)
        {
            int colonIndex = host.LastIndexOf(':');
            if (colonIndex > 0 &&
                colonIndex < host.Length - 1 &&
                int.TryParse(host.Substring(colonIndex + 1), out int parsedPort) &&
                parsedPort >= MinPort &&
                parsedPort <= MaxPort)
            {
                return (host.Substring(0, colonIndex), parsedPort);
            }

            return (host, DefaultSshPort);
        }

        private (ConnectionInfo Info, PrivateKeyFile KeyFile) ConnectWithKey(string host, int port, SshArgs args)
        {
            PrivateKeyFile pk = !string.IsNullOrEmpty(args.password)
                ? new PrivateKeyFile(args.keypath, args.password)
                : new PrivateKeyFile(args.keypath);

            AuthenticationMethod am = new PrivateKeyAuthenticationMethod(args.username, new PrivateKeyFile[] { pk });
            return (new ConnectionInfo(host, port, args.username, am), pk);
        }
        private ConnectionInfo ConnectWithUsernamePass(string host, int port, SshArgs args)
        {
            PasswordAuthenticationMethod authenticationMethod = new PasswordAuthenticationMethod(args.username, args.password);
            return new ConnectionInfo(host, port, args.username, authenticationMethod);
        }

        private static void DisposeSession(SshClient client, ShellStream stream, PrivateKeyFile? keyFile)
        {
            try { stream.Close(); } catch { }
            try { stream.Dispose(); } catch { }
            try
            {
                if (client.IsConnected)
                {
                    client.Disconnect();
                }
            }
            catch { }
            try { client.Dispose(); } catch { }
            try { keyFile?.Dispose(); } catch { }
        }

        public void Interact(InteractMessage message)
        {
            if (!this.sessions.TryGetValue(message.task_id, out var session))
            {
                this.messageManager.AddInteractMessage(new InteractMessage()
                {
                    task_id = message.task_id,
                    data = Misc.Base64Encode("Session exited."),
                    message_type = InteractiveMessageType.Exit,
                });
                return;
            }
            try
            {
                switch (message.message_type)
                {
                    case InteractiveMessageType.Input:
                        session.Stream.Write(Misc.Base64Decode(message.data));
                        break;
                    case InteractiveMessageType.Output:
                        break;
                    case InteractiveMessageType.Error:
                        break;
                    case InteractiveMessageType.Exit:
                        if (this.sessions.TryRemove(message.task_id, out var exitingSession))
                        {
                            DisposeSession(exitingSession.Client, exitingSession.Stream, exitingSession.KeyFile);
                        }
                        break;
                    case InteractiveMessageType.Escape:
                        session.Stream.WriteByte(EscapeKeyByte);
                        break;
                    case InteractiveMessageType.CtrlA:
                        session.Stream.WriteByte(0x01);
                        break;
                    case InteractiveMessageType.CtrlB:
                        session.Stream.WriteByte(0x02);
                        break;
                    case InteractiveMessageType.CtrlC:
                        session.Stream.WriteByte(0x03);
                        break;
                    case InteractiveMessageType.CtrlD:
                        session.Stream.WriteByte(0x04);
                        break;
                    case InteractiveMessageType.CtrlE:
                        session.Stream.WriteByte(0x05);
                        break;
                    case InteractiveMessageType.CtrlF:
                        session.Stream.WriteByte(0x06);
                        break;
                    case InteractiveMessageType.CtrlG:
                        session.Stream.WriteByte(0x07);
                        break;
                    case InteractiveMessageType.Backspace:
                        session.Stream.WriteByte(0x08);
                        break;
                    case InteractiveMessageType.Tab:
                        session.Stream.WriteByte(0x09);
                        break;
                    case InteractiveMessageType.CtrlK:
                        session.Stream.WriteByte(0x0B);
                        break;
                    case InteractiveMessageType.CtrlL:
                        session.Stream.WriteByte(0x0C);
                        break;
                    case InteractiveMessageType.CtrlN:
                        session.Stream.WriteByte(0x0E);
                        break;
                    case InteractiveMessageType.CtrlP:
                        session.Stream.WriteByte(0x10);
                        break;
                    case InteractiveMessageType.CtrlQ:
                        session.Stream.WriteByte(0x11);
                        break;
                    case InteractiveMessageType.CtrlR:
                        session.Stream.WriteByte(0x12);
                        break;
                    case InteractiveMessageType.CtrlS:
                        session.Stream.WriteByte(0x13);
                        break;
                    case InteractiveMessageType.CtrlU:
                        session.Stream.WriteByte(0x15);
                        break;
                    case InteractiveMessageType.CtrlW:
                        session.Stream.WriteByte(0x17);
                        break;
                    case InteractiveMessageType.CtrlY:
                        session.Stream.WriteByte(0x19);
                        break;
                    case InteractiveMessageType.CtrlZ:
                        session.Stream.WriteByte(0x1A);
                        break;
                    default:
                        break;
                }
            }
            catch
            {
            }
        }
    }
}


