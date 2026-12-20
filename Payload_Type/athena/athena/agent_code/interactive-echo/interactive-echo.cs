using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    public class Plugin : IInteractivePlugin, IPlugin
    {
        public string Name => "interactive-echo";
        private IMessageManager messageManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            messageManager.AddInteractMessage(new InteractMessage()
            {
                task_id = job.task.id,
                data = Misc.Base64Encode("Ready to echo"),
                message_type = InteractiveMessageType.Output,
            });
            return Task.CompletedTask;
        }

        public void Interact(InteractMessage message)
        {
            if (message is null)
            {
                return;
            }

            try
            {
                if (message.message_type == InteractiveMessageType.Exit)
                {
                    messageManager.AddInteractMessage(new InteractMessage()
                    {
                        task_id = message.task_id,
                        data = Misc.Base64Encode("Exited."),
                        message_type = InteractiveMessageType.Exit,
                    });
                    messageManager.WriteComplete(message.task_id);
                    return;
                }

                messageManager.AddInteractMessage(new InteractMessage()
                {
                    task_id = message.task_id,
                    data = message.data,
                    message_type = InteractiveMessageType.Output,
                });
            }
            catch
            {
            }
        }
    }
}
