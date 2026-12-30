using System.Collections.Concurrent;
using Agent.Interfaces;
using Agent.Models;
using Agent.ShellInternal;
using Agent.Utilities;

namespace Agent
{
    public class Plugin : IInteractivePlugin
    {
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

        private readonly ConcurrentDictionary<string, ShellSessionRunner> _runningProcs = new();
        private readonly IMessageManager _messageManager;
        private readonly ITokenManager? _tokenManager;
        private readonly Func<ShellStartOptions, IShellSessionBackend>? _backendFactory;
        private readonly Func<ShellStartOptions, IShellSessionBackend>? _fallbackFactory;

        public string Name => "shell";

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            _messageManager = messageManager;
            _tokenManager = tokenManager;
        }

        internal Plugin(
            IMessageManager messageManager,
            ITokenManager? tokenManager,
            Func<ShellStartOptions, IShellSessionBackend> backendFactory,
            Func<ShellStartOptions, IShellSessionBackend>? fallbackFactory = null)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(backendFactory);
            _messageManager = messageManager;
            _tokenManager = tokenManager;
            _backendFactory = backendFactory;
            _fallbackFactory = fallbackFactory;
        }

        public Task Execute(ServerJob job)
        {
            if (job is null || job.task is null)
            {
                return Task.CompletedTask;
            }

            if (!ShellArgs.TryParse(job.task.parameters, out ShellArgs args, out string parseError))
            {
                _messageManager.Write(parseError, job.task.id, true, "error");
                return Task.CompletedTask;
            }

            string command = !string.IsNullOrWhiteSpace(args.Shell)
                ? args.Shell.Trim()
                : PtyStreamHelpers.ResolveDefaultShell();
            (short cols, short rows) = args.ResolveDimensions();

            var options = new ShellStartOptions(command, cols, rows, job.task.token);
            CancellationToken token = job.cancellationtokensource?.Token ?? CancellationToken.None;
            var runner = new ShellSessionRunner(
                options,
                job.task.id,
                _messageManager,
                _tokenManager,
                exitedTaskId => _runningProcs.TryRemove(exitedTaskId, out _),
                token,
                _backendFactory,
                _fallbackFactory);

            if (!_runningProcs.TryAdd(job.task.id, runner))
            {
                _messageManager.Write("Session already exists for this task.", job.task.id, true, "error");
                return Task.CompletedTask;
            }

            if (!runner.Start())
            {
                _runningProcs.TryRemove(job.task.id, out _);
            }

            return Task.CompletedTask;
        }

        public void Interact(InteractMessage message)
        {
            if (message is null || !_runningProcs.TryGetValue(message.task_id, out ShellSessionRunner? runner))
            {
                return;
            }

            if (message.message_type == InteractiveMessageType.Input)
            {
                byte[] input = Misc.Base64DecodeToByteArray(message.data);
                runner.WriteInput(input);
                return;
            }

            if (message.message_type == InteractiveMessageType.Exit)
            {
                runner.Stop();
                _runningProcs.TryRemove(message.task_id, out _);
                return;
            }

            if (ControlKeyBytes.TryGetValue(message.message_type, out byte controlByte))
            {
                runner.WriteControlByte(controlByte);
            }
        }
    }
}
