using System.Collections.Concurrent;
using System.Text.Json;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using folder_triage;

namespace Agent
{
    public class Plugin : IFilePlugin
    {
        private const int DefaultChunkSize = 512_000;

        public string Name => "folder-triage";

        private readonly IMessageManager _messageManager;
        private readonly Func<IAccessEvaluator> _accessEvaluatorFactory;
        private readonly bool _requiresWindows;
        private readonly int _chunkSize;
        private readonly Lock _catalogLock = new();
        private readonly ConcurrentDictionary<string, PendingFileFetchState> _pendingFetches = new();
        private RuleCatalog? _cachedDefaultCatalog;

        public Plugin(
            IMessageManager messageManager,
            IAgentConfig config,
            ILogger logger,
            ITokenManager tokenManager,
            ISpawner spawner,
            IPythonManager pythonManager)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(config);
            _messageManager = messageManager;
            _accessEvaluatorFactory = CreateWindowsAccessEvaluator;
            _requiresWindows = true;
            _chunkSize = config.chunk_size > 0 ? config.chunk_size : DefaultChunkSize;
        }

        internal Plugin(
            IMessageManager messageManager,
            Func<IAccessEvaluator> accessEvaluatorFactory,
            int chunkSize = DefaultChunkSize)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(accessEvaluatorFactory);
            _messageManager = messageManager;
            _accessEvaluatorFactory = accessEvaluatorFactory;
            _requiresWindows = false;
            _chunkSize = chunkSize > 0 ? chunkSize : DefaultChunkSize;
        }

        public async Task Execute(ServerJob job)
        {
            ArgumentNullException.ThrowIfNull(job);

            if (_requiresWindows && !OperatingSystem.IsWindows())
            {
                _messageManager.WriteError(job.task.id, "folder-triage is only supported on Windows.", "unsupported_os");
                return;
            }

            if (!FolderTriageRequestParser.TryParse(job.task.parameters, out FolderTriageOptions? options, out string? error, out string? errorCode))
            {
                _messageManager.WriteError(job.task.id, error!, errorCode!);
                return;
            }

            Queue<PendingFileItem> filesToFetch = BuildFetchQueue(options!);
            if (filesToFetch.Count == 0)
            {
                await RunWithPreparedRulesAsync(job, options!, null, null).ConfigureAwait(false);
                return;
            }

            if (options!.DefaultRulesFileId is null && options.RulesFileId is null && GetCachedDefaultCatalog() is null)
            {
                _messageManager.WriteError(
                    job.task.id,
                    "No rules loaded. Supply default_rules_file on the first run or provide rules_file.",
                    "missing_rules");
                return;
            }

            BeginFileFetch(job, options, filesToFetch);
        }

        public async Task HandleNextMessage(ServerTaskingResponse response)
        {
            ArgumentNullException.ThrowIfNull(response);

            if (!_pendingFetches.TryGetValue(response.task_id, out PendingFileFetchState? state))
            {
                _messageManager.WriteError(response.task_id, "Failed to get job", "job_not_found");
                return;
            }

            FetchStepResult step;
            lock (state.SyncLock)
            {
                step = ProcessChunkLocked(state, response);
            }

            if (step.ShouldCleanup)
            {
                RemoveAndDisposeFetchState(response.task_id);
                _messageManager.CompleteJob(response.task_id);
                return;
            }

            if (step.NextRequest is not null)
            {
                _messageManager.AddTaskResponse(step.NextRequest);
                return;
            }

            if (!step.ReadyToScan)
            {
                return;
            }

            RemoveAndDisposeFetchState(response.task_id);
            await FinalizeAndScanAsync(step).ConfigureAwait(false);
        }

        private void BeginFileFetch(ServerJob job, FolderTriageOptions options, Queue<PendingFileItem> filesToFetch)
        {
            PendingFileItem first = filesToFetch.Dequeue();
            var state = new PendingFileFetchState(job, options, _chunkSize, filesToFetch, first);
            if (!_pendingFetches.TryAdd(job.task.id, state))
            {
                state.Dispose();
                _messageManager.WriteError(job.task.id, "Failed to add job to tracker.", "tracker_error");
                return;
            }

            CancellationToken jobToken = job.cancellationtokensource?.Token ?? CancellationToken.None;
            state.SetCancelRegistration(jobToken.Register(state.CloseBuffer));

            _messageManager.AddTaskResponse(BuildInitialChunkRequest(job.task.id, state.CurrentUploadJob));
        }

        private FetchStepResult ProcessChunkLocked(PendingFileFetchState state, ServerTaskingResponse response)
        {
            ServerUploadJob uploadJob = state.CurrentUploadJob;
            if ((uploadJob.cancellationtokensource?.IsCancellationRequested ?? false) || state.Buffer is null)
            {
                _messageManager.WriteError(response.task_id, "Cancellation Requested", "cancelled");
                return FetchStepResult.Cleanup();
            }

            if (!string.IsNullOrEmpty(response.file_id)
                && !string.Equals(response.file_id, uploadJob.file_id, StringComparison.OrdinalIgnoreCase))
            {
                _messageManager.WriteError(response.task_id, $"Unexpected file_id '{response.file_id}'.", "unexpected_file_id");
                return FetchStepResult.Cleanup();
            }

            int totalChunks = uploadJob.total_chunks;
            UploadChunkValidation validation = FileTransferHelper.ValidateUploadChunk(
                response,
                uploadJob.chunk_num,
                ref totalChunks);
            uploadJob.total_chunks = totalChunks;

            if (validation.Status == UploadChunkStatus.Duplicate)
            {
                return FetchStepResult.Send(BuildNextChunkRequest(response.task_id, uploadJob, uploadJob.chunk_num - 1));
            }

            if (validation.Status == UploadChunkStatus.Error)
            {
                _messageManager.WriteError(response.task_id, validation.ErrorMessage, validation.ErrorCode);
                return FetchStepResult.Cleanup();
            }

            state.Buffer.Write(validation.Bytes, 0, validation.Bytes.Length);
            int completedChunk = uploadJob.chunk_num;
            uploadJob.chunk_num++;

            if (completedChunk < uploadJob.total_chunks)
            {
                return FetchStepResult.Send(BuildNextChunkRequest(response.task_id, uploadJob, completedChunk));
            }

            return CompleteCurrentFileLocked(state, response.task_id);
        }

        private static FetchStepResult CompleteCurrentFileLocked(PendingFileFetchState state, string taskId)
        {
            byte[] fileBytes = state.Buffer!.ToArray();
            state.StoreCompletedFile(fileBytes);

            if (state.RemainingFiles.TryDequeue(out PendingFileItem next))
            {
                state.AdvanceTo(next);
                return FetchStepResult.Send(BuildInitialChunkRequest(taskId, state.CurrentUploadJob));
            }

            return FetchStepResult.Ready(
                state.RootJob,
                state.Options,
                state.DefaultRulesBytes,
                state.CustomRulesBytes,
                state.InputListBytes);
        }

        private async Task FinalizeAndScanAsync(FetchStepResult ready)
        {
            if (ready.InputListBytes is not null)
            {
                FolderTriageRequestParser.AppendTargetsFromBytes(ready.InputListBytes, ready.Options!.Targets);
                if (ready.Options.Targets.Count == 0)
                {
                    _messageManager.WriteError(ready.RootJob!.task.id, "At least one folder or share target is required.", "invalid_arguments");
                    return;
                }
            }

            await RunWithPreparedRulesAsync(
                ready.RootJob!,
                ready.Options!,
                ready.DefaultRulesBytes,
                ready.CustomRulesBytes).ConfigureAwait(false);
        }

        private async Task RunWithPreparedRulesAsync(
            ServerJob job,
            FolderTriageOptions options,
            byte[]? defaultRulesBytes,
            byte[]? customRulesBytes)
        {
            if (!TryPrepareRules(
                options,
                defaultRulesBytes,
                customRulesBytes,
                out PreparedRuleSet? rules,
                out IReadOnlyList<string>? certPasswords,
                out string? rulesError,
                out string? rulesErrorCode))
            {
                _messageManager.WriteError(job.task.id, rulesError!, rulesErrorCode!);
                return;
            }

            await ExecuteScanAsync(job, options, rules!, certPasswords!).ConfigureAwait(false);
        }

        private async Task ExecuteScanAsync(
            ServerJob job,
            FolderTriageOptions options,
            PreparedRuleSet rules,
            IReadOnlyList<string> certPasswords)
        {
            CancellationToken jobToken = job.cancellationtokensource?.Token ?? CancellationToken.None;
            using var timeoutCts = options.TimeoutSeconds > 0
                ? new CancellationTokenSource(TimeSpan.FromSeconds(options.TimeoutSeconds))
                : null;
            using var linkedCts = timeoutCts is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(jobToken, timeoutCts.Token)
                : null;
            CancellationToken effectiveToken = linkedCts?.Token ?? jobToken;

            try
            {
                // Construct inside Execute so WindowsIdentity.GetCurrent() captures any active impersonation token.
                IAccessEvaluator evaluator = _accessEvaluatorFactory();
                var sink = new MessageManagerFindingSink(_messageManager, job.task.id);
                var scanner = new FolderScanner(rules, evaluator, sink, certPasswords);
                await scanner.ScanAsync(options, effectiveToken).ConfigureAwait(false);
                _messageManager.WriteComplete(job.task.id, BuildTriageEvents(options.Targets));
            }
            catch (OperationCanceledException)
            {
                _messageManager.WriteComplete(job.task.id, BuildTriageEvents(options.Targets));
            }
            catch (Exception ex)
            {
                _messageManager.WriteNdJsonError(job.task.id, ex.Message, "folder_triage_error");
            }
        }

        private static Dictionary<string, string>? BuildTriageEvents(IReadOnlyList<string> targets)
        {
            if (targets.Count == 0)
            {
                return null;
            }

            if (targets.Count == 1)
            {
                return MessageManagerExtensions.CreateEventMap("fo", targets[0], ExtractUncHost(targets[0]));
            }

            string preview = MessageManagerExtensions.FormatItemPreview(targets);
            return MessageManagerExtensions.CreateEventMap("fo", $"Triage scan of {targets.Count} targets ({preview})");
        }

        private static string? ExtractUncHost(string path)
        {
            if (!path.StartsWith(@"\\", StringComparison.Ordinal) || path.Length <= 2)
            {
                return null;
            }

            int end = path.IndexOf('\\', 2);
            return end > 2 ? path[2..end] : path[2..];
        }

        private bool TryPrepareRules(
            FolderTriageOptions options,
            byte[]? defaultRulesBytes,
            byte[]? customRulesBytes,
            out PreparedRuleSet? prepared,
            out IReadOnlyList<string>? certPasswords,
            out string? error,
            out string? errorCode)
        {
            prepared = null;
            certPasswords = null;
            error = null;
            errorCode = null;

            try
            {
                (PreparedRuleSet? builtDefault, RuleCatalog? updatedDefault) =
                    TryUpdateCachedDefault(options, defaultRulesBytes, customRulesBytes is not null);

                if (customRulesBytes is not null)
                {
                    RuleCatalog custom = RuleCatalog.Parse(Misc.GetEncoding(customRulesBytes).GetString(customRulesBytes));
                    prepared = PreparedRuleSet.Build(custom.CloneRules(), options.InterestLevel);
                    certPasswords = custom.CertPasswords ?? (updatedDefault ?? GetCachedDefaultCatalog())?.CertPasswords ?? [];
                    return true;
                }

                if (builtDefault is not null)
                {
                    prepared = builtDefault;
                    certPasswords = updatedDefault?.CertPasswords ?? [];
                    return true;
                }

                RuleCatalog? cached = GetCachedDefaultCatalog();
                if (cached is null)
                {
                    error = "No rules loaded. Supply default_rules_file on the first run or provide rules_file.";
                    errorCode = "missing_rules";
                    return false;
                }

                prepared = PreparedRuleSet.Build(cached.CloneRules(), options.InterestLevel);
                certPasswords = cached.CertPasswords ?? [];
                return true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or ArgumentException)
            {
                error = $"Failed to load rules: {ex.Message}";
                errorCode = "invalid_rules";
                return false;
            }
        }

        private (PreparedRuleSet? Prepared, RuleCatalog? Catalog) TryUpdateCachedDefault(
            FolderTriageOptions options,
            byte[]? defaultRulesBytes,
            bool hasCustomRules)
        {
            if (defaultRulesBytes is null)
            {
                return (null, null);
            }

            string defaultJson = Misc.GetEncoding(defaultRulesBytes).GetString(defaultRulesBytes);
            RuleCatalog parsedDefault = RuleCatalog.Parse(defaultJson);
            int validationInterest = hasCustomRules ? 0 : options.InterestLevel;
            PreparedRuleSet built = PreparedRuleSet.Build(parsedDefault.CloneRules(), validationInterest);

            lock (_catalogLock)
            {
                _cachedDefaultCatalog = parsedDefault;
            }

            return (hasCustomRules ? null : built, parsedDefault);
        }

        private RuleCatalog? GetCachedDefaultCatalog()
        {
            lock (_catalogLock)
            {
                return _cachedDefaultCatalog;
            }
        }

        private void RemoveAndDisposeFetchState(string taskId)
        {
            if (_pendingFetches.TryRemove(taskId, out PendingFileFetchState? state))
            {
                state.Dispose();
            }
        }

        private static Queue<PendingFileItem> BuildFetchQueue(FolderTriageOptions options)
        {
            var queue = new Queue<PendingFileItem>();
            if (!string.IsNullOrEmpty(options.DefaultRulesFileId))
            {
                queue.Enqueue(new PendingFileItem(PendingFileKind.DefaultRules, options.DefaultRulesFileId));
            }

            if (!string.IsNullOrEmpty(options.RulesFileId))
            {
                queue.Enqueue(new PendingFileItem(PendingFileKind.CustomRules, options.RulesFileId));
            }

            if (!string.IsNullOrEmpty(options.InputListFileId))
            {
                queue.Enqueue(new PendingFileItem(PendingFileKind.InputList, options.InputListFileId));
            }

            return queue;
        }

        private static UploadTaskResponse BuildInitialChunkRequest(string taskId, ServerUploadJob uploadJob)
        {
            return new UploadTaskResponse
            {
                task_id = taskId,
                upload = new UploadTaskResponseData
                {
                    chunk_size = uploadJob.chunk_size,
                    chunk_num = uploadJob.chunk_num,
                    file_id = uploadJob.file_id,
                    full_path = string.Empty,
                },
                user_output = string.Empty,
            };
        }

        private static UploadTaskResponse BuildNextChunkRequest(string taskId, ServerUploadJob uploadJob, int completedChunk)
        {
            return new UploadTaskResponse
            {
                task_id = taskId,
                status = $"Processed {completedChunk}/{uploadJob.total_chunks}",
                user_output = string.Empty,
                upload = new UploadTaskResponseData
                {
                    chunk_num = uploadJob.chunk_num,
                    file_id = uploadJob.file_id,
                    chunk_size = uploadJob.chunk_size,
                    full_path = string.Empty,
                },
            };
        }

        private static IAccessEvaluator CreateWindowsAccessEvaluator()
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("folder-triage is only supported on Windows.");
            }

            return new EffectiveAccessEvaluator();
        }

        private enum PendingFileKind
        {
            DefaultRules,
            CustomRules,
            InputList,
        }

        private readonly record struct PendingFileItem(PendingFileKind Kind, string FileId);

        private readonly record struct FetchStepResult(
            bool ShouldCleanup,
            bool ReadyToScan,
            UploadTaskResponse? NextRequest,
            ServerJob? RootJob,
            FolderTriageOptions? Options,
            byte[]? DefaultRulesBytes,
            byte[]? CustomRulesBytes,
            byte[]? InputListBytes)
        {
            public static FetchStepResult Cleanup() => new(true, false, null, null, null, null, null, null);
            public static FetchStepResult Send(UploadTaskResponse req) => new(false, false, req, null, null, null, null, null);
            public static FetchStepResult Ready(
                ServerJob rootJob,
                FolderTriageOptions options,
                byte[]? defaultRulesBytes,
                byte[]? customRulesBytes,
                byte[]? inputListBytes) =>
                new(false, true, null, rootJob, options, defaultRulesBytes, customRulesBytes, inputListBytes);
        }

        private sealed class PendingFileFetchState : IDisposable
        {
            private bool _disposed;

            public object SyncLock { get; } = new();
            public ServerJob RootJob { get; }
            public FolderTriageOptions Options { get; }
            public int ChunkSize { get; }
            public Queue<PendingFileItem> RemainingFiles { get; }
            public PendingFileItem CurrentItem { get; private set; }
            public ServerUploadJob CurrentUploadJob { get; private set; }
            public MemoryStream? Buffer { get; private set; } = new();
            public byte[]? DefaultRulesBytes { get; private set; }
            public byte[]? CustomRulesBytes { get; private set; }
            public byte[]? InputListBytes { get; private set; }
            private CancellationTokenRegistration _cancelRegistration;

            public void SetCancelRegistration(CancellationTokenRegistration registration)
            {
                bool shouldDispose = false;
                lock (SyncLock)
                {
                    if (_disposed)
                    {
                        shouldDispose = true;
                    }
                    else
                    {
                        _cancelRegistration = registration;
                    }
                }

                if (shouldDispose)
                {
                    registration.Dispose();
                }
            }

            public PendingFileFetchState(
                ServerJob rootJob,
                FolderTriageOptions options,
                int chunkSize,
                Queue<PendingFileItem> remainingFiles,
                PendingFileItem firstItem)
            {
                RootJob = rootJob;
                Options = options;
                ChunkSize = chunkSize;
                RemainingFiles = remainingFiles;
                CurrentItem = firstItem;
                CurrentUploadJob = CreateUploadJob(rootJob, chunkSize, firstItem.FileId);
            }

            public void StoreCompletedFile(byte[] fileBytes)
            {
                switch (CurrentItem.Kind)
                {
                    case PendingFileKind.DefaultRules:
                        DefaultRulesBytes = fileBytes;
                        break;
                    case PendingFileKind.CustomRules:
                        CustomRulesBytes = fileBytes;
                        break;
                    case PendingFileKind.InputList:
                        InputListBytes = fileBytes;
                        break;
                }
            }

            public void AdvanceTo(PendingFileItem nextItem)
            {
                Buffer?.Dispose();
                Buffer = new MemoryStream();
                CurrentItem = nextItem;
                CurrentUploadJob = CreateUploadJob(RootJob, ChunkSize, nextItem.FileId);
            }

            public void CloseBuffer()
            {
                lock (SyncLock)
                {
                    Buffer?.Dispose();
                    Buffer = null;
                }
            }

            public void Dispose()
            {
                CancellationTokenRegistration registration;
                lock (SyncLock)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    registration = _cancelRegistration;
                    _cancelRegistration = default;
                    Buffer?.Dispose();
                    Buffer = null;
                }

                // Dispose outside SyncLock to avoid deadlocking against the cancellation callback.
                registration.Dispose();
            }

            private static ServerUploadJob CreateUploadJob(ServerJob rootJob, int chunkSize, string fileId) =>
                new(rootJob, chunkSize)
                {
                    file_id = fileId,
                    chunk_num = 1,
                };
        }

        private sealed class MessageManagerFindingSink : IFindingSink
        {
            private readonly IMessageManager _messageManager;
            private readonly string _taskId;

            public MessageManagerFindingSink(IMessageManager messageManager, string taskId)
            {
                _messageManager = messageManager;
                _taskId = taskId;
            }

            public void WriteFinding(ScanFinding finding)
            {
                var payload = new FolderTriageFindingOutput
                {
                    Kind = finding.Kind.ToWireString(),
                    Triage = finding.Triage.ToWireString(),
                    Rule = finding.RuleName,
                    Access = finding.Access.ToShortString(),
                    Path = finding.Path,
                    AlternativePath = finding.AlternativePath,
                    SizeBytes = finding.SizeBytes,
                    LastWriteUtc = finding.LastWriteUtc == default
                        ? null
                        : finding.LastWriteUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    Matched = finding.MatchedText.Length == 0 ? null : finding.MatchedText,
                    Context = finding.Context.Length == 0 ? null : finding.Context,
                };

                _messageManager.WriteNdJson(_taskId, payload, FolderTriageJsonContext.Default.FolderTriageFindingOutput);
            }
        }
    }
}
