using System.Collections.Concurrent;
using System.Text.Json;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Agent.Models;
using Agent.Interfaces;
using Agent.Utilities;

namespace Agent.Managers
{
    public class TokenManager : ITokenManager
    {
        private sealed record TokenMetadata(string Name, string User);

        private static readonly ConcurrentDictionary<int, SafeAccessTokenHandle> tokens = new();
        private static readonly ConcurrentDictionary<int, TokenMetadata> tokenMetadata = new();
        private static int _nextTokenId = 0;
        private readonly ILogger logger;

        public TokenManager(ILogger logger)
        {
            this.logger = logger;
        }

        public bool Impersonate(int i)
        {
            if (tokens.TryGetValue(i, out var handle) && !handle.IsInvalid && !handle.IsClosed)
            {
                return Native.ImpersonateLoggedOnUser(handle);
            }
            return false;
        }

        public void RunTaskImpersonated(IPlugin plug, ServerJob job)
        {
            if (plug is null || job?.task is null)
            {
                return;
            }

            var handle = this.GetImpersonationContext(job.task.token);
            if (handle is null || handle.IsInvalid || handle.IsClosed)
            {
                string message = $"Invalid or missing token handle for token ID {job.task.token}.";
                logger.Debug(message);
                throw new InvalidOperationException(message);
            }

            RunImpersonatedOrThrow(handle, () => plug.Execute(job));
        }

        public void HandleFilePluginImpersonated(IFilePlugin plug, ServerJob job, ServerTaskingResponse response)
        {
            if (plug is null || job?.task is null)
            {
                return;
            }

            var handle = this.GetImpersonationContext(job.task.token);
            if (handle is null || handle.IsInvalid || handle.IsClosed)
            {
                string message = $"Invalid or missing token handle for token ID {job.task.token}.";
                logger.Debug(message);
                throw new InvalidOperationException(message);
            }

            RunImpersonatedOrThrow(handle, () => plug.HandleNextMessage(response));
        }

        public void HandleInteractivePluginImpersonated(IInteractivePlugin plug, ServerJob job, InteractMessage message)
        {
            if (plug is null || job?.task is null)
            {
                return;
            }

            var handle = this.GetImpersonationContext(job.task.token);
            if (handle is null || handle.IsInvalid || handle.IsClosed)
            {
                string error = $"Invalid or missing token handle for token ID {job.task.token}.";
                logger.Debug(error);
                throw new InvalidOperationException(error);
            }

            try
            {
                WindowsIdentity.RunImpersonated(handle, () => plug.Interact(message));
            }
            catch (Exception e)
            {
                logger.Debug(e.ToString());
                throw;
            }
        }

        private void RunImpersonatedOrThrow(SafeAccessTokenHandle handle, Func<Task> action)
        {
            try
            {
                WindowsIdentity.RunImpersonatedAsync(handle, action).GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                logger.Debug(e.ToString());
                throw;
            }
        }

        public string List(ServerJob job)
        {
            var items = new List<TokenListItemOutput>(tokens.Count);
            foreach (KeyValuePair<int, SafeAccessTokenHandle> entry in tokens.OrderBy(kvp => kvp.Key))
            {
                tokenMetadata.TryGetValue(entry.Key, out TokenMetadata? meta);
                items.Add(new TokenListItemOutput
                {
                    TokenId = entry.Key,
                    Name = meta?.Name ?? string.Empty,
                    User = meta?.User ?? string.Empty,
                });
            }

            return new TaskResponse()
            {
                completed = true,
                user_output = JsonSerializer.Serialize(items, StructuredOutputJsonContext.Default.ListTokenListItemOutput),
                task_id = job.task.id,
            }.ToJson();
        }

        public bool Revert()
        {
            return Native.RevertToSelf();
        }

        public int getIntegrity()
        {
            bool isAdmin;
            using (var identity = WindowsIdentity.GetCurrent())
            {
                var principal = new WindowsPrincipal(identity);
                isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
            }

            return isAdmin ? 3 : 2;
        }

        public TokenTaskResponse AddToken(SafeAccessTokenHandle hToken, CreateToken tokenOptions, string task_id)
        {
            if (hToken is null || hToken.IsInvalid || hToken.IsClosed)
            {
                return new TokenTaskResponse()
                {
                    completed = true,
                    status = "error",
                    user_output = JsonSerializer.Serialize(
                        new ErrorOutput { Error = "Invalid token handle.", Code = "invalid_token" },
                        StructuredOutputJsonContext.Default.ErrorOutput),
                    task_id = task_id,
                };
            }

            if (tokenOptions is null || string.IsNullOrWhiteSpace(tokenOptions.username))
            {
                return new TokenTaskResponse()
                {
                    completed = true,
                    status = "error",
                    user_output = JsonSerializer.Serialize(
                        new ErrorOutput { Error = "Username is required.", Code = "invalid_arguments" },
                        StructuredOutputJsonContext.Default.ErrorOutput),
                    task_id = task_id,
                };
            }

            int tokenId = Interlocked.Increment(ref _nextTokenId);
            Token token = new Token()
            {
                action = "add",
                Handle = hToken.DangerousGetHandle().ToInt64(),
                description = tokenOptions.name,
                token_id = tokenId
            };
            if (tokenOptions.username.Contains('@'))
            {
                string[] split = tokenOptions.username.Split('@', 2);
                token.user = $"{split[1]}\\{split[0]}";
            }
            else
            {
                token.user = $"{tokenOptions.domain}\\{tokenOptions.username}";
            }

            tokens[token.token_id] = hToken;
            tokenMetadata[token.token_id] = new TokenMetadata(token.description ?? string.Empty, token.user ?? string.Empty);

            string action = string.Equals(tokenOptions.domain, "stolen", StringComparison.OrdinalIgnoreCase)
                ? "steal"
                : "make";

            string structuredOutput = JsonSerializer.Serialize(
                new TokenActionOutput
                {
                    Action = action,
                    TokenId = token.token_id,
                    User = token.user ?? string.Empty,
                    Description = token.description ?? string.Empty,
                    ProcessId = token.process_id,
                    Handle = token.Handle,
                },
                StructuredOutputJsonContext.Default.TokenActionOutput);

            return new TokenTaskResponse()
            {
                completed = true,
                user_output = structuredOutput,
                task_id = task_id,
                tokens = new List<Token>() { token },
                callback_tokens = new List<CallbackToken> { new CallbackToken()
                {
                    action = "add",
                    host = System.Net.Dns.GetHostName(),
                    token_id = token.token_id,
                } }

            };
        }

        public SafeAccessTokenHandle GetImpersonationContext(int id)
        {
            return tokens.TryGetValue(id, out var handle) ? handle : SafeAccessTokenHandle.InvalidHandle;
        }
    }
}
