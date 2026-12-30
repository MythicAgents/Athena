using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Agent.Interfaces;
using Agent.Models;

namespace Agent.Managers
{
    /// <summary>
    /// Unix/macOS token manager implementation (impersonation tokens are unsupported on non-Windows platforms).
    /// </summary>
    public sealed class TokenManager : ITokenManager
    {
        internal const int IntegrityLevelMedium = 2;
        internal const int IntegrityLevelHigh = 3;

        private readonly ILogger _logger;

        /// <summary>
        /// Initializes a new instance of <see cref="TokenManager"/>.
        /// </summary>
        public TokenManager(ILogger logger)
        {
            ArgumentNullException.ThrowIfNull(logger);
            _logger = logger;
        }

        /// <inheritdoc />
        public string List(ServerJob job)
        {
            return new TaskResponse
            {
                completed = true,
                user_output = JsonSerializer.Serialize(
                    new List<TokenListItemOutput>(),
                    StructuredOutputJsonContext.Default.ListTokenListItemOutput),
                task_id = job.task.id,
            }.ToJson();
        }

        /// <inheritdoc />
        public int GetIntegrity()
        {
            return Native.geteuid() == 0 ? IntegrityLevelHigh : IntegrityLevelMedium;
        }

        /// <inheritdoc />
        public TokenTaskResponse AddToken(SafeAccessTokenHandle hToken, CreateToken tokenOptions, string taskId)
        {
            return new TokenTaskResponse
            {
                user_output = JsonSerializer.Serialize(
                    new ErrorOutput { Error = "Token operations are not supported on this platform.", Code = "unsupported_platform" },
                    StructuredOutputJsonContext.Default.ErrorOutput),
                task_id = taskId,
                completed = true,
                status = "error",
            };
        }

        /// <inheritdoc />
        public bool RemoveToken(int tokenId) => false;

        /// <inheritdoc />
        public TokenTaskResponse RemoveToken(int tokenId, string taskId) => new()
        {
            user_output = JsonSerializer.Serialize(
                new ErrorOutput { Error = "Token operations are not supported on this platform.", Code = "unsupported_platform" },
                StructuredOutputJsonContext.Default.ErrorOutput),
            task_id = taskId,
            completed = true,
            status = "error",
        };

        /// <inheritdoc />
        public SafeAccessTokenHandle GetImpersonationContext(int tokenId)
        {
#pragma warning disable CA1416 // Sentinel invalid handle required by cross-platform ITokenManager contract.
            return SafeAccessTokenHandle.InvalidHandle;
#pragma warning restore CA1416
        }

        /// <inheritdoc />
        public Task RunTaskImpersonatedAsync(IPlugin plug, ServerJob job) =>
            RunOrThrowAsync(() => plug.Execute(job));

        /// <inheritdoc />
        public Task HandleFilePluginImpersonatedAsync(IFilePlugin plug, ServerJob job, ServerTaskingResponse response) =>
            RunOrThrowAsync(() => plug.HandleNextMessage(response));

        /// <inheritdoc />
        public void HandleInteractivePluginImpersonated(IInteractivePlugin plug, ServerJob job, InteractMessage message)
        {
            try
            {
                plug.Interact(message);
            }
            catch (Exception e)
            {
                _logger.Debug(e.ToString());
                throw;
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
        }

        private async Task RunOrThrowAsync(Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.Debug(e.ToString());
                throw;
            }
        }
    }
}
