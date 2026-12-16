using Microsoft.Win32.SafeHandles;
using Agent.Models;
using Agent.Interfaces;

namespace Agent.Managers
{
    public class TokenManager : ITokenManager
    {
        private readonly ILogger logger;

        public TokenManager(ILogger logger)
        {
            this.logger = logger;
        }

        public bool Impersonate(int i)
        {
            return false;
        }

        public string List(ServerJob job)
        {
            return string.Empty;
        }

        public bool Revert()
        {
            return false;
        }

        public int getIntegrity()
        {
            return Native.geteuid() == 0 ? 3 : 2;
        }

        public TokenTaskResponse AddToken(SafeAccessTokenHandle hToken, CreateToken tokenOptions, string task_id)
        {
            return new TokenTaskResponse()
            {
                user_output = "not supported in this configuration.",
                task_id = task_id,
                completed = true,
                status = "error",
            };
        }

        public SafeAccessTokenHandle GetImpersonationContext(int id)
        {
            return SafeAccessTokenHandle.InvalidHandle;
        }

        public void RunTaskImpersonated(IPlugin plug, ServerJob job)
        {
            if (plug is null)
            {
                return;
            }

            _ = RunSafeAsync(() => plug.Execute(job));
        }

        public void HandleFilePluginImpersonated(IFilePlugin plug, ServerJob job, ServerTaskingResponse response)
        {
            if (plug is null)
            {
                return;
            }

            _ = RunSafeAsync(() => plug.HandleNextMessage(response));
        }

        public void HandleInteractivePluginImpersonated(IInteractivePlugin plug, ServerJob job, InteractMessage message)
        {
            if (plug is null)
            {
                return;
            }

            try
            {
                plug.Interact(message);
            }
            catch (Exception e)
            {
                logger.Debug(e.ToString());
            }
        }

        private async Task RunSafeAsync(Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                logger.Debug(e.ToString());
            }
        }
    }
}
