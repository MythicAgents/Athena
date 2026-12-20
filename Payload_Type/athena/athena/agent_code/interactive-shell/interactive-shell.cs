using System.Collections.Concurrent;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    public class Plugin : IInteractivePlugin
    {
        public string Name => "interactive-shell";
        private ConcurrentDictionary<string, ProcessRunner> runningProcs = new ConcurrentDictionary<string, ProcessRunner>();
        private IMessageManager messageManager { get; set; }
        private ITokenManager tokenManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.tokenManager = tokenManager;
        }
        public Task Execute(ServerJob job)
        {
            Dictionary<string, string> args = Misc.ConvertJsonStringToDict(job.task.parameters);

            string shell = args.TryGetValue("shell", out var requestedShell) && !string.IsNullOrEmpty(requestedShell)
                ? requestedShell
                : GetDefaultShell();

            ProcessRunner runner = new ProcessRunner(
                shell,
                job.task.id,
                messageManager,
                exitedTaskId => runningProcs.TryRemove(exitedTaskId, out _));
            runningProcs[job.task.id] = runner;
            if (!runner.Start())
            {
                runningProcs.TryRemove(job.task.id, out _);
            }
            return Task.CompletedTask;
        }

        private string GetDefaultShell()
        {
            if (OperatingSystem.IsWindows())
            {
                // Windows
                return "cmd.exe";
            }
            else
            {
                // Linux or macOS
                return Environment.GetEnvironmentVariable("SHELL") ?? "/bin/bash"; // You may need to adjust this based on the specific distribution or configuration.
            }
        }

        public void Interact(InteractMessage message)
        {
            if (message is null || !this.runningProcs.TryGetValue(message.task_id, out var runner))
            {
                return;
            }

            switch (message.message_type)
            {
                case InteractiveMessageType.Input:
                    runner.Write(Misc.Base64Decode(message.data));
                    break;
                case InteractiveMessageType.Output:
                case InteractiveMessageType.Error:
                    break;
                case InteractiveMessageType.Exit:
                    runner.Stop();
                    this.runningProcs.TryRemove(message.task_id, out _);
                    break;
                case InteractiveMessageType.Escape:
                    runner.Write((byte)0x1B);
                    break;
                case InteractiveMessageType.CtrlA:
                    runner.Write((byte)0x01);
                    break;
                case InteractiveMessageType.CtrlB:
                    runner.Write((byte)0x02);
                    break;
                case InteractiveMessageType.CtrlC:
                    runner.Write((byte)0x03);
                    break;
                case InteractiveMessageType.CtrlD:
                    runner.Write((byte)0x04);
                    break;
                case InteractiveMessageType.CtrlE:
                    runner.Write((byte)0x05);
                    break;
                case InteractiveMessageType.CtrlF:
                    runner.Write((byte)0x06);
                    break;
                case InteractiveMessageType.CtrlG:
                    runner.Write((byte)0x07);
                    break;
                case InteractiveMessageType.Backspace:
                    runner.Write((byte)0x08);
                    break;
                case InteractiveMessageType.Tab:
                    runner.Write((byte)0x09);
                    break;
                case InteractiveMessageType.CtrlK:
                    runner.Write((byte)0x0B);
                    break;
                case InteractiveMessageType.CtrlL:
                    runner.Write((byte)0x0C);
                    break;
                case InteractiveMessageType.CtrlN:
                    runner.Write((byte)0x0E);
                    break;
                case InteractiveMessageType.CtrlP:
                    runner.Write((byte)0x10);
                    break;
                case InteractiveMessageType.CtrlQ:
                    runner.Write((byte)0x11);
                    break;
                case InteractiveMessageType.CtrlR:
                    runner.Write((byte)0x12);
                    break;
                case InteractiveMessageType.CtrlS:
                    runner.Write((byte)0x13);
                    break;
                case InteractiveMessageType.CtrlU:
                    runner.Write((byte)0x15);
                    break;
                case InteractiveMessageType.CtrlW:
                    runner.Write((byte)0x17);
                    break;
                case InteractiveMessageType.CtrlY:
                    runner.Write((byte)0x19);
                    break;
                case InteractiveMessageType.CtrlZ:
                    runner.Write((byte)0x1A);
                    break;
                default:
                    break;
            }
        }
    }
}
