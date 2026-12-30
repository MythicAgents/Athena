using Agent.Models;
using Microsoft.Win32.SafeHandles;

namespace Agent.Interfaces
{
    /// <summary>
    /// Manages tracked impersonation tokens and executes plugin work under a token's security context.
    /// </summary>
    public interface ITokenManager : IDisposable
    {
        /// <summary>
        /// Registers a token handle and takes ownership of it on success.
        /// </summary>
        TokenTaskResponse AddToken(SafeAccessTokenHandle hToken, CreateToken tokenOptions, string taskId);

        /// <summary>
        /// Removes a tracked token by ID and disposes its underlying handle once no in-flight operations remain.
        /// </summary>
        bool RemoveToken(int tokenId);

        /// <summary>
        /// Removes a tracked token by ID, schedules handle disposal once no in-flight operations remain,
        /// and returns a <see cref="TokenTaskResponse"/> updating Mythic's <c>tokens</c> and <c>callback_tokens</c>.
        /// </summary>
        TokenTaskResponse RemoveToken(int tokenId, string taskId);

        /// <summary>
        /// Serializes the list of tracked tokens as a JSON <see cref="TaskResponse"/>.
        /// </summary>
        string List(ServerJob job);

        /// <summary>
        /// Returns the current process integrity level (0 = Untrusted, 1 = Low, 2 = Medium, 3 = High, 4 = System).
        /// </summary>
        int GetIntegrity();

        /// <summary>
        /// Returns a caller-owned duplicate handle for the specified token ID, or
        /// <see cref="SafeAccessTokenHandle.InvalidHandle"/> if not found. The caller must dispose valid handles.
        /// </summary>
        SafeAccessTokenHandle GetImpersonationContext(int tokenId);

        /// <summary>
        /// Executes an async plugin job while impersonating the token specified on <paramref name="job"/>.
        /// </summary>
        Task RunTaskImpersonatedAsync(IPlugin plug, ServerJob job);

        /// <summary>
        /// Handles an async file-plugin response while impersonating the token specified on <paramref name="job"/>.
        /// </summary>
        Task HandleFilePluginImpersonatedAsync(IFilePlugin plug, ServerJob job, ServerTaskingResponse response);

        /// <summary>
        /// Handles a synchronous interactive-plugin message while impersonating the token specified on <paramref name="job"/>.
        /// </summary>
        void HandleInteractivePluginImpersonated(IInteractivePlugin plug, ServerJob job, InteractMessage message);
    }
}
