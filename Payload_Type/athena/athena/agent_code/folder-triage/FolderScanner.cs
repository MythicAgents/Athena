using System.Collections.Concurrent;

namespace folder_triage
{
    internal interface IFindingSink
    {
        void WriteFinding(ScanFinding finding);
    }

    internal sealed class FolderScanner
    {
        private const string SccmDirName = "SCCMContentLib";
        private const string SccmShareName = "SCCMContentLib$";
        private const string SccmDataLibName = "DataLib";

        private readonly PreparedRuleSet _rules;
        private readonly IAccessEvaluator _access;
        private readonly IFindingSink _sink;
        private readonly CertInspector _certs;

        public FolderScanner(
            PreparedRuleSet rules,
            IAccessEvaluator access,
            IFindingSink sink,
            IReadOnlyList<string>? certPasswords = null)
        {
            ArgumentNullException.ThrowIfNull(rules);
            ArgumentNullException.ThrowIfNull(access);
            ArgumentNullException.ThrowIfNull(sink);
            _rules = rules;
            _access = access;
            _sink = sink;
            _certs = new CertInspector(certPasswords);
        }

        public async Task ScanAsync(FolderTriageOptions options, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(options);
            foreach (string target in options.Targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ScanTargetAsync(target, options, cancellationToken).ConfigureAwait(false);
            }
        }

        internal static bool IsUncPath(string path)
        {
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return path.StartsWith(@"\\", StringComparison.Ordinal)
                && !path.StartsWith(@"\\?\", StringComparison.Ordinal)
                && !path.StartsWith(@"\\.\", StringComparison.Ordinal);
        }

        private async Task ScanTargetAsync(string targetPath, FolderTriageOptions options, CancellationToken cancellationToken)
        {
            ClassifierRule? matchedRule = EvaluateShareRules(targetPath, out bool discarded);
            if (discarded)
            {
                return;
            }

            FindingKind rootKind = IsUncPath(targetPath) ? FindingKind.Share : FindingKind.Directory;
            string defaultRootRule = rootKind == FindingKind.Share ? "ShareAccess" : "FolderAccess";
            AccessRights rights = Directory.Exists(targetPath)
                ? _access.EvaluateDirectory(targetPath)
                : new AccessRights(false, false, false);

            if (!rights.HasAnyAccess)
            {
                if (options.LogDeniedTargets)
                {
                    _sink.WriteFinding(new ScanFinding(rootKind, Triage.Gray, "Denied", rights, targetPath));
                }

                return;
            }

            EmitRootFindingIfInteresting(new RootTarget(targetPath, rootKind, defaultRootRule), rights, matchedRule, options.InterestLevel);
            if (!options.RootsOnly)
            {
                await RunWorkQueueAsync(targetPath, options, cancellationToken).ConfigureAwait(false);
            }
        }

        private void EmitRootFindingIfInteresting(
            RootTarget root,
            AccessRights rights,
            ClassifierRule? matchedRule,
            int interestLevel)
        {
            Triage baseTriage = rights.CanWrite || rights.CanModify ? Triage.Yellow : Triage.Green;
            Triage triage = RuleMatcher.PickHigherTriage(baseTriage, matchedRule?.Triage);
            if (PreparedRuleSet.TriageSeverity(triage) < interestLevel)
            {
                return;
            }

            _sink.WriteFinding(new ScanFinding(root.Kind, triage, matchedRule?.RuleName ?? root.DefaultRule, rights, root.Path));
        }

        private ClassifierRule? EvaluateShareRules(string sharePath, out bool discarded)
        {
            discarded = false;
            foreach (ClassifierRule rule in _rules.ShareRules)
            {
                if (RuleMatcher.MatchText(rule, sharePath, 0) is null)
                {
                    continue;
                }

                if (rule.MatchAction == MatchAction.Discard)
                {
                    discarded = true;
                    return rule;
                }

                if (rule.MatchAction == MatchAction.Snaffle)
                {
                    return rule;
                }
            }

            return null;
        }

        private async Task RunWorkQueueAsync(string rootPath, FolderTriageOptions options, CancellationToken cancellationToken)
        {
            using var state = new WorkState(rootPath, cancellationToken);
            int workerCount = Math.Clamp(options.MaxThreads, FolderTriageOptions.MinThreads, FolderTriageOptions.MaxThreadCount);
            var workers = new Task[workerCount];
            for (int i = 0; i < workerCount; i++)
            {
                workers[i] = Task.Run(() => DrainQueueAsync(state, options, cancellationToken), cancellationToken);
            }

            await Task.WhenAll(workers).ConfigureAwait(false);
        }

        private async Task DrainQueueAsync(WorkState state, FolderTriageOptions options, CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    if (!await WaitForSignalAsync(state, cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }

                    ProcessNextQueuedDirectory(state, options, cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                state.CancelAll();
                throw;
            }
        }

        private void ProcessNextQueuedDirectory(WorkState state, FolderTriageOptions options, CancellationToken cancellationToken)
        {
            if (!state.Queue.TryDequeue(out WalkDir dir))
            {
                return;
            }

            try
            {
                ProcessDirectory(dir, options, state.Enqueue, cancellationToken);
            }
            finally
            {
                state.CompleteOne();
            }
        }

        private static async Task<bool> WaitForSignalAsync(WorkState state, CancellationToken cancellationToken)
        {
            try
            {
                await state.Signal.WaitAsync(state.DoneCts.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }
        }

        private void ProcessDirectory(
            WalkDir dir,
            FolderTriageOptions options,
            Action<WalkDir> enqueue,
            CancellationToken cancellationToken)
        {
            if (dir.SccmBase is null && TryEnterSccm(dir.Path, enqueue))
            {
                return;
            }

            foreach (string file in SafeEnumerate(() => Directory.EnumerateFiles(dir.Path)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ProcessFileEntry(file, dir.SccmBase, options, cancellationToken);
            }

            foreach (DirectoryInfo subDir in SafeEnumerate(() => new DirectoryInfo(dir.Path).EnumerateDirectories()))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsReparsePoint(subDir.Attributes))
                {
                    continue;
                }

                if (ShouldWalkSubdir(subDir.FullName, options.InterestLevel))
                {
                    enqueue(new WalkDir(subDir.FullName, dir.SccmBase));
                }
            }
        }

        internal static bool IsReparsePoint(FileAttributes attributes) =>
            (attributes & FileAttributes.ReparsePoint) != 0;

        internal static ReadOnlySpan<char> GetLeafSegment(string path)
        {
            ReadOnlySpan<char> trimmed = path.AsSpan().TrimEnd("\\/".AsSpan());
            int separatorIndex = trimmed.LastIndexOfAny('\\', '/');
            return separatorIndex >= 0 ? trimmed[(separatorIndex + 1)..] : trimmed;
        }

        private static bool TryEnterSccm(string dirPath, Action<WalkDir> enqueue)
        {
            ReadOnlySpan<char> name = GetLeafSegment(dirPath);
            if (!name.Equals(SccmDirName, StringComparison.OrdinalIgnoreCase) &&
                !name.Equals(SccmShareName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string dataLib = Path.Combine(dirPath, SccmDataLibName);
            if (Directory.Exists(dataLib))
            {
                enqueue(new WalkDir(dataLib, dirPath));
            }

            return true;
        }

        private void ProcessFileEntry(
            string filePath,
            string? sccmBase,
            FolderTriageOptions options,
            CancellationToken cancellationToken)
        {
            try
            {
                if (sccmBase is null)
                {
                    EvaluateFile(new FileTarget(new FileInfo(filePath), null), options, cancellationToken);
                }
                else if (RuleMatcher.TryResolveSccmFile(filePath, sccmBase, out FileTarget resolved))
                {
                    EvaluateFile(resolved, options, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathTooLongException)
            {
            }
        }

        private bool ShouldWalkSubdir(string dirPath, int interestLevel)
        {
            foreach (ClassifierRule rule in _rules.DirectoryRules)
            {
                if (RuleMatcher.MatchText(rule, dirPath, 0) is null)
                {
                    continue;
                }

                if (rule.MatchAction == MatchAction.Discard)
                {
                    return false;
                }

                if (rule.MatchAction == MatchAction.Snaffle && PreparedRuleSet.TriageSeverity(rule.Triage) >= interestLevel)
                {
                    _sink.WriteFinding(new ScanFinding(FindingKind.Directory, rule.Triage, rule.RuleName, new AccessRights(true, false, false), dirPath));
                }
            }

            return true;
        }

        private void EvaluateFile(FileTarget target, FolderTriageOptions options, CancellationToken cancellationToken)
        {
            var context = new FileEvalContext(target, options, cancellationToken);
            foreach (ClassifierRule rule in _rules.FileRules)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ApplyFileRule(rule, ref context))
                {
                    return;
                }
            }
        }

        private bool ApplyFileRule(ClassifierRule rule, ref FileEvalContext context)
        {
            var query = new RuleMatchQuery(context.Target, context.Options.ContextBytes, _rules);
            if (!RuleMatcher.TryMatchRuleInput(rule, query, out MatchResult? match))
            {
                return false;
            }

            return rule.MatchAction switch
            {
                MatchAction.Discard => true,
                MatchAction.Snaffle => EmitSnaffle(rule, context.Target, match, context.Options.InterestLevel),
                MatchAction.CheckForKeys => EmitCertCheck(rule, context.Target, context.Options.InterestLevel),
                MatchAction.Relay => RelayRule(rule, ref context),
                _ => false,
            };
        }

        private bool EmitSnaffle(ClassifierRule rule, FileTarget target, MatchResult? match, int interestLevel)
        {
            if (IsDiscardedByPostMatch(target))
            {
                return true;
            }

            EmitFileFinding(rule, target, match ?? default, interestLevel);
            return false;
        }

        private bool EmitCertCheck(ClassifierRule rule, FileTarget target, int interestLevel)
        {
            if (IsDiscardedByPostMatch(target))
            {
                return true;
            }

            IReadOnlyList<string> reasons = _certs.Inspect(target.Info, target.AltPath);
            if (reasons.Count > 0)
            {
                EmitFileFinding(rule, target, new MatchResult(string.Empty, string.Join(',', reasons)), interestLevel);
            }

            return false;
        }

        private bool RelayRule(ClassifierRule rule, ref FileEvalContext context)
        {
            if (rule.RelayTargets is null)
            {
                return false;
            }

            HashSet<string> visited = context.VisitedRelays ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string nextName in rule.RelayTargets)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (!visited.Add(nextName))
                {
                    continue;
                }

                if (!_rules.ByName.TryGetValue(nextName, out ClassifierRule? nextRule))
                {
                    continue;
                }

                ApplyRelayedRule(nextRule, ref context);
            }

            return false;
        }

        private void ApplyRelayedRule(ClassifierRule nextRule, ref FileEvalContext context)
        {
            if (nextRule.EnumerationScope == RuleScope.ContentsEnumeration)
            {
                MatchResult? match = RuleMatcher.EvaluateContent(nextRule, context.Target, context.Options, ref context.CachedContent);
                if (match is not null)
                {
                    EmitFileFinding(nextRule, context.Target, match.Value, context.Options.InterestLevel);
                }
            }
            else if (nextRule.EnumerationScope == RuleScope.FileEnumeration)
            {
                ApplyFileRule(nextRule, ref context);
            }
        }

        private void EmitFileFinding(ClassifierRule rule, FileTarget target, MatchResult match, int interestLevel)
        {
            if (PreparedRuleSet.TriageSeverity(rule.Triage) < interestLevel || IsDiscardedByPostMatch(target))
            {
                return;
            }

            AccessRights rights = _access.EvaluateFile(target.Info);
            if (!rights.HasAnyAccess)
            {
                return;
            }

            _sink.WriteFinding(new ScanFinding(FindingKind.File, rule.Triage, rule.RuleName, rights, target.Info.FullName)
            {
                SizeBytes = target.Info.Length,
                LastWriteUtc = target.Info.LastWriteTimeUtc,
                MatchedText = match.Matched ?? string.Empty,
                Context = match.Context ?? string.Empty,
                AlternativePath = target.AltPath,
            });
        }

        private bool IsDiscardedByPostMatch(FileTarget target)
        {
            foreach (ClassifierRule post in _rules.PostMatchRules)
            {
                if (post.MatchAction == MatchAction.Discard && RuleMatcher.TryMatchRuleInput(post, new RuleMatchQuery(target, 0, _rules), out _))
                {
                    return true;
                }
            }

            return false;
        }

        private static IEnumerable<T> SafeEnumerate<T>(Func<IEnumerable<T>> factory)
        {
            try
            {
                return factory().ToList();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or IOException)
            {
                return [];
            }
        }

        private readonly record struct RootTarget(string Path, FindingKind Kind, string DefaultRule);
        private readonly record struct WalkDir(string Path, string? SccmBase);

        private struct FileEvalContext
        {
            public FileTarget Target { get; }
            public FolderTriageOptions Options { get; }
            public CancellationToken CancellationToken { get; }
            public string? CachedContent;
            public HashSet<string>? VisitedRelays;

            public FileEvalContext(FileTarget target, FolderTriageOptions options, CancellationToken cancellationToken)
            {
                Target = target;
                Options = options;
                CancellationToken = cancellationToken;
                CachedContent = null;
                VisitedRelays = null;
            }
        }

        private sealed class WorkState : IDisposable
        {
            private int _pending = 1;
            public ConcurrentQueue<WalkDir> Queue { get; } = new();
            public SemaphoreSlim Signal { get; } = new(1);
            public CancellationTokenSource DoneCts { get; }

            public WorkState(string rootPath, CancellationToken callerToken)
            {
                Queue.Enqueue(new WalkDir(rootPath, null));
                DoneCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            }

            public void Enqueue(WalkDir dir)
            {
                Interlocked.Increment(ref _pending);
                Queue.Enqueue(dir);
                Signal.Release();
            }

            public void CancelAll() => DoneCts.Cancel();

            public void CompleteOne()
            {
                if (Interlocked.Decrement(ref _pending) == 0)
                {
                    DoneCts.Cancel();
                }
            }

            public void Dispose()
            {
                DoneCts.Dispose();
                Signal.Dispose();
            }
        }
    }
}
