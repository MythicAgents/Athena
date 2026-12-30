using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent.Managers
{
    /// <summary>
    /// Manages Windows access tokens and executes plugin work under impersonated security contexts.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class TokenManager : ITokenManager
    {
        internal const int IntegrityLevelUntrusted = 0;
        internal const int IntegrityLevelLow = 1;
        internal const int IntegrityLevelMedium = 2;
        internal const int IntegrityLevelHigh = 3;
        internal const int IntegrityLevelSystem = 4;

        private const uint TokenIntegrityLevelInfoClass = 25;
        private const uint SecurityMandatoryLowRid = 0x00001000;
        private const uint SecurityMandatoryMediumRid = 0x00002000;
        private const uint SecurityMandatoryHighRid = 0x00003000;
        private const uint SecurityMandatorySystemRid = 0x00004000;

        private readonly ConcurrentDictionary<int, TokenEntry> _tokens = new();
        private readonly ILogger _logger;
        private int _nextTokenId;
        private int _disposed;

        /// <summary>
        /// Initializes a new instance of <see cref="TokenManager"/>.
        /// </summary>
        public TokenManager(ILogger logger)
        {
            ArgumentNullException.ThrowIfNull(logger);
            _logger = logger;
        }

        /// <inheritdoc />
        public Task RunTaskImpersonatedAsync(IPlugin plug, ServerJob job) =>
            RunImpersonatedAsync(job.task.token, () => plug.Execute(job));

        /// <inheritdoc />
        public Task HandleFilePluginImpersonatedAsync(IFilePlugin plug, ServerJob job, ServerTaskingResponse response) =>
            RunImpersonatedAsync(job.task.token, () => plug.HandleNextMessage(response));

        /// <inheritdoc />
        public void HandleInteractivePluginImpersonated(IInteractivePlugin plug, ServerJob job, InteractMessage message)
        {
            TokenEntry entry = AcquireTokenOrThrow(job.task.token);
            try
            {
                WindowsIdentity.RunImpersonated(entry.Handle, () => plug.Interact(message));
            }
            catch (Exception e)
            {
                _logger.Debug(e.ToString());
                throw;
            }
            finally
            {
                entry.Release();
            }
        }

        /// <inheritdoc />
        public string List(ServerJob job)
        {
            var items = new List<TokenListItemOutput>(_tokens.Count);
            foreach (KeyValuePair<int, TokenEntry> pair in _tokens.OrderBy(kvp => kvp.Key))
            {
                items.Add(new TokenListItemOutput
                {
                    TokenId = pair.Key,
                    Name = pair.Value.Name,
                    User = pair.Value.User,
                });
            }

            return new TaskResponse
            {
                completed = true,
                user_output = JsonSerializer.Serialize(items, StructuredOutputJsonContext.Default.ListTokenListItemOutput),
                task_id = job.task.id,
            }.ToJson();
        }

        /// <inheritdoc />
        public int GetIntegrity()
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            if (TryGetTokenIntegrityRid(identity.AccessToken, out uint rid))
            {
                return MapIntegrityRid(rid);
            }

            if (identity.IsSystem)
            {
                return IntegrityLevelSystem;
            }

            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator)
                ? IntegrityLevelHigh
                : IntegrityLevelMedium;
        }

        /// <inheritdoc />
        public TokenTaskResponse AddToken(SafeAccessTokenHandle hToken, CreateToken tokenOptions, string taskId)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (hToken is null || hToken.IsInvalid || hToken.IsClosed)
            {
                return CreateErrorResponse(taskId, "Invalid token handle.", "invalid_token");
            }

            if (string.IsNullOrWhiteSpace(tokenOptions.username))
            {
                return CreateErrorResponse(taskId, "Username is required.", "invalid_arguments");
            }

            if (!TryFormatUser(tokenOptions, out string formattedUser))
            {
                return CreateErrorResponse(taskId, "Invalid username format.", "invalid_arguments");
            }

            return RegisterToken(hToken, tokenOptions, taskId, formattedUser);
        }

        /// <inheritdoc />
        public bool RemoveToken(int tokenId)
        {
            if (tokenId <= 0 || !_tokens.TryRemove(tokenId, out TokenEntry? entry))
            {
                return false;
            }

            entry.MarkForDisposal();
            return true;
        }

        /// <inheritdoc />
        public TokenTaskResponse RemoveToken(int tokenId, string taskId)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (tokenId <= 0 || !_tokens.TryRemove(tokenId, out TokenEntry? entry))
            {
                return CreateErrorResponse(taskId, $"Token ID {tokenId} not found.", "token_not_found");
            }

            string description = entry.Name;
            string user = entry.User;
            long handle = !entry.Handle.IsClosed && !entry.Handle.IsInvalid
                ? entry.Handle.DangerousGetHandle().ToInt64()
                : 0;

            entry.MarkForDisposal();

            Token token = new Token
            {
                action = "remove",
                Handle = handle,
                description = description,
                token_id = tokenId,
                user = user,
                process_id = 0,
            };

            return BuildTokenResponse(taskId, "remove", Dns.GetHostName(), token);
        }

        /// <inheritdoc />
        public SafeAccessTokenHandle GetImpersonationContext(int tokenId)
        {
            if (Volatile.Read(ref _disposed) != 0 || tokenId <= 0)
            {
                return SafeAccessTokenHandle.InvalidHandle;
            }

            if (!_tokens.TryGetValue(tokenId, out TokenEntry? entry) || !entry.TryAcquire())
            {
                return SafeAccessTokenHandle.InvalidHandle;
            }

            try
            {
                return DuplicateHandleOrInvalid(entry.Handle);
            }
            finally
            {
                entry.Release();
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            foreach (int key in _tokens.Keys)
            {
                if (_tokens.TryRemove(key, out TokenEntry? entry))
                {
                    entry.MarkForDisposal();
                }
            }
        }

        internal static int MapIntegrityRid(uint rid) => rid switch
        {
            >= SecurityMandatorySystemRid => IntegrityLevelSystem,
            >= SecurityMandatoryHighRid => IntegrityLevelHigh,
            >= SecurityMandatoryMediumRid => IntegrityLevelMedium,
            >= SecurityMandatoryLowRid => IntegrityLevelLow,
            _ => IntegrityLevelUntrusted,
        };

        internal static bool TryFormatUser(CreateToken tokenOptions, out string formattedUser)
        {
            string username = tokenOptions.username.Trim();
            if (username.Contains('@'))
            {
                string[] parts = username.Split('@', 2);
                if (string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
                {
                    formattedUser = string.Empty;
                    return false;
                }

                formattedUser = $"{parts[1].Trim()}\\{parts[0].Trim()}";
                return true;
            }

            if (username.Contains('\\') || string.IsNullOrWhiteSpace(tokenOptions.domain))
            {
                formattedUser = username;
                return true;
            }

            formattedUser = $"{tokenOptions.domain.Trim()}\\{username}";
            return true;
        }

        private async Task RunImpersonatedAsync(int tokenId, Func<Task> action)
        {
            TokenEntry entry = AcquireTokenOrThrow(tokenId);
            try
            {
                await WindowsIdentity.RunImpersonatedAsync(entry.Handle, action).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.Debug(e.ToString());
                throw;
            }
            finally
            {
                entry.Release();
            }
        }

        private TokenEntry AcquireTokenOrThrow(int tokenId)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (tokenId > 0 && _tokens.TryGetValue(tokenId, out TokenEntry? entry) && entry.TryAcquire())
            {
                return entry;
            }

            string message = $"Invalid or missing token handle for token ID {tokenId}.";
            _logger.Debug(message);
            throw new InvalidOperationException(message);
        }

        private TokenTaskResponse RegisterToken(
            SafeAccessTokenHandle hToken,
            CreateToken tokenOptions,
            string taskId,
            string formattedUser)
        {
            string description = tokenOptions.name ?? string.Empty;
            string action = string.IsNullOrWhiteSpace(tokenOptions.action)
                ? "make"
                : tokenOptions.action.Trim().ToLowerInvariant();
            int tokenId = Interlocked.Increment(ref _nextTokenId);

            Token token = new Token
            {
                action = "add",
                Handle = hToken.DangerousGetHandle().ToInt64(),
                description = description,
                token_id = tokenId,
                user = formattedUser,
                process_id = tokenOptions.process_id,
            };

            TokenTaskResponse response = BuildTokenResponse(taskId, action, Dns.GetHostName(), token);
            _tokens[tokenId] = new TokenEntry(hToken, description, formattedUser);
            if (Volatile.Read(ref _disposed) != 0)
            {
                if (_tokens.TryRemove(tokenId, out TokenEntry? removed))
                {
                    removed.MarkForDisposal();
                }

                throw new ObjectDisposedException(nameof(TokenManager));
            }

            return response;
        }

        private static TokenTaskResponse BuildTokenResponse(string taskId, string action, string hostName, Token token)
        {
            string structuredOutput = JsonSerializer.Serialize(
                new TokenActionOutput
                {
                    Action = action,
                    TokenId = token.token_id,
                    User = token.user,
                    Description = token.description,
                    ProcessId = token.process_id,
                    Handle = token.Handle,
                },
                StructuredOutputJsonContext.Default.TokenActionOutput);

            return new TokenTaskResponse
            {
                completed = true,
                user_output = structuredOutput,
                task_id = taskId,
                tokens = new List<Token> { token },
                callback_tokens = new List<CallbackToken>
                {
                    new CallbackToken
                    {
                        action = token.action,
                        host = hostName,
                        token_id = token.token_id,
                    },
                },
            };
        }

        private static TokenTaskResponse CreateErrorResponse(string taskId, string error, string code)
        {
            return new TokenTaskResponse
            {
                completed = true,
                status = "error",
                user_output = JsonSerializer.Serialize(
                    new ErrorOutput { Error = error, Code = code },
                    StructuredOutputJsonContext.Default.ErrorOutput),
                task_id = taskId,
            };
        }

        private static SafeAccessTokenHandle DuplicateHandleOrInvalid(SafeAccessTokenHandle sourceHandle)
        {
            IntPtr currentProcess = Native.GetCurrentProcess();
            bool duplicated = Native.DuplicateTokenHandle(
                currentProcess,
                sourceHandle,
                currentProcess,
                out SafeAccessTokenHandle targetHandle,
                0,
                false,
                Native.DUPLICATE_SAME_ACCESS);

            if (!duplicated || targetHandle.IsInvalid)
            {
                targetHandle.Dispose();
                return SafeAccessTokenHandle.InvalidHandle;
            }

            return targetHandle;
        }

        private static unsafe bool TryGetTokenIntegrityRid(SafeAccessTokenHandle tokenHandle, out uint rid)
        {
            rid = 0;
            Native.GetTokenInformation(tokenHandle, TokenIntegrityLevelInfoClass, IntPtr.Zero, 0, out uint requiredLength);
            if (requiredLength < (uint)sizeof(Native.TOKEN_MANDATORY_LABEL))
            {
                return false;
            }

            IntPtr buffer = Marshal.AllocHGlobal((int)requiredLength);
            try
            {
                if (!Native.GetTokenInformation(tokenHandle, TokenIntegrityLevelInfoClass, buffer, requiredLength, out _))
                {
                    return false;
                }

                IntPtr sidPtr = ((Native.TOKEN_MANDATORY_LABEL*)buffer)->Label.Sid;
                return TryReadLastSubAuthority(sidPtr, out rid);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static bool TryReadLastSubAuthority(IntPtr sidPtr, out uint rid)
        {
            rid = 0;
            if (sidPtr == IntPtr.Zero)
            {
                return false;
            }

            IntPtr countPtr = Native.GetSidSubAuthorityCount(sidPtr);
            if (countPtr == IntPtr.Zero)
            {
                return false;
            }

            byte count = Marshal.ReadByte(countPtr);
            if (count == 0)
            {
                return false;
            }

            IntPtr ridPtr = Native.GetSidSubAuthority(sidPtr, (uint)(count - 1));
            if (ridPtr == IntPtr.Zero)
            {
                return false;
            }

            rid = (uint)Marshal.ReadInt32(ridPtr);
            return true;
        }

        private sealed class TokenEntry
        {
            private readonly object _sync = new();
            private int _activeUsers;
            private bool _disposalPending;

            public SafeAccessTokenHandle Handle { get; }
            public string Name { get; }
            public string User { get; }

            public TokenEntry(SafeAccessTokenHandle handle, string name, string user)
            {
                Handle = handle;
                Name = name;
                User = user;
            }

            public bool TryAcquire()
            {
                lock (_sync)
                {
                    if (_disposalPending || Handle.IsInvalid || Handle.IsClosed)
                    {
                        return false;
                    }

                    _activeUsers++;
                    return true;
                }
            }

            public void Release()
            {
                bool disposeNow;
                lock (_sync)
                {
                    _activeUsers--;
                    disposeNow = _disposalPending && _activeUsers == 0;
                }

                if (disposeNow)
                {
                    Handle.Dispose();
                }
            }

            public void MarkForDisposal()
            {
                bool disposeNow;
                lock (_sync)
                {
                    if (_disposalPending)
                    {
                        return;
                    }

                    _disposalPending = true;
                    disposeNow = _activeUsers == 0;
                }

                if (disposeNow)
                {
                    Handle.Dispose();
                }
            }
        }
    }
}
