using Microsoft.Win32.SafeHandles;

namespace Agent.Tests.TestClasses
{
    internal class TestTokenManager : ITokenManager
    {
        public TokenTaskResponse AddToken(SafeAccessTokenHandle hToken, CreateToken tokenOptions, string taskId)
        {
            throw new NotImplementedException();
        }

        public bool RemoveToken(int tokenId)
        {
            throw new NotImplementedException();
        }

        public TokenTaskResponse RemoveToken(int tokenId, string taskId)
        {
            throw new NotImplementedException();
        }

        public SafeAccessTokenHandle GetImpersonationContext(int tokenId)
        {
            throw new NotImplementedException();
        }

        public int GetIntegrity()
        {
            return 1;
        }

        public Task HandleFilePluginImpersonatedAsync(IFilePlugin plug, ServerJob job, ServerTaskingResponse response)
        {
            throw new NotImplementedException();
        }

        public void HandleInteractivePluginImpersonated(IInteractivePlugin plug, ServerJob job, InteractMessage message)
        {
            throw new NotImplementedException();
        }

        public string List(ServerJob job)
        {
            throw new NotImplementedException();
        }

        public Task RunTaskImpersonatedAsync(IPlugin plug, ServerJob job)
        {
            throw new NotImplementedException();
        }

        public void Dispose()
        {
        }
    }
}
