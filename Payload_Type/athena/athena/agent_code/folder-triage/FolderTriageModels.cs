using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace folder_triage
{
    internal enum RuleScope
    {
        ShareEnumeration,
        DirectoryEnumeration,
        FileEnumeration,
        ContentsEnumeration,
        PostMatch,
    }

    internal enum MatchAction
    {
        Discard,
        SendToNextScope,
        Snaffle,
        Relay,
        CheckForKeys,
        EnterArchive,
    }

    internal enum MatchLoc
    {
        ShareName,
        FilePath,
        FileName,
        FileExtension,
        FileContentAsString,
        FileContentAsBytes,
        FileLength,
        FileMD5,
    }

    internal enum MatchListType
    {
        Exact,
        Contains,
        Regex,
        EndsWith,
        StartsWith,
    }

    internal enum Triage
    {
        Black = 0,
        Green = 1,
        Yellow = 2,
        Red = 3,
        Gray = 4,
    }

    internal enum FindingKind
    {
        Share,
        Directory,
        File,
    }

    internal static class EnumWireNames
    {
        public static string ToWireString(this FindingKind kind) => kind switch
        {
            FindingKind.Share => "Share",
            FindingKind.Directory => "Directory",
            FindingKind.File => "File",
            _ => "File",
        };

        public static string ToWireString(this Triage triage) => triage switch
        {
            Triage.Black => "Black",
            Triage.Green => "Green",
            Triage.Yellow => "Yellow",
            Triage.Red => "Red",
            Triage.Gray => "Gray",
            _ => "Gray",
        };

        public static RuleScope ParseRuleScope(string value) => value.Trim().ToLowerInvariant() switch
        {
            "shareenumeration" or "folderenumeration" or "rootenumeration" => RuleScope.ShareEnumeration,
            "directoryenumeration" => RuleScope.DirectoryEnumeration,
            "fileenumeration" => RuleScope.FileEnumeration,
            "contentsenumeration" => RuleScope.ContentsEnumeration,
            "postmatch" => RuleScope.PostMatch,
            _ => throw new InvalidDataException($"Unknown EnumerationScope '{value}'."),
        };

        public static MatchAction ParseMatchAction(string value) => value.Trim().ToLowerInvariant() switch
        {
            "discard" => MatchAction.Discard,
            "sendtonextscope" => MatchAction.SendToNextScope,
            "snaffle" => MatchAction.Snaffle,
            "relay" => MatchAction.Relay,
            "checkforkeys" => MatchAction.CheckForKeys,
            "enterarchive" => MatchAction.EnterArchive,
            _ => throw new InvalidDataException($"Unknown MatchAction '{value}'."),
        };

        public static MatchLoc ParseMatchLoc(string value) => value.Trim().ToLowerInvariant() switch
        {
            "sharename" or "foldername" or "rootpath" => MatchLoc.ShareName,
            "filepath" => MatchLoc.FilePath,
            "filename" => MatchLoc.FileName,
            "fileextension" => MatchLoc.FileExtension,
            "filecontentasstring" => MatchLoc.FileContentAsString,
            "filecontentasbytes" => MatchLoc.FileContentAsBytes,
            "filelength" => MatchLoc.FileLength,
            "filemd5" => MatchLoc.FileMD5,
            _ => throw new InvalidDataException($"Unknown MatchLocation '{value}'."),
        };

        public static MatchListType ParseMatchListType(string value) => value.Trim().ToLowerInvariant() switch
        {
            "exact" => MatchListType.Exact,
            "contains" => MatchListType.Contains,
            "regex" => MatchListType.Regex,
            "endswith" => MatchListType.EndsWith,
            "startswith" => MatchListType.StartsWith,
            _ => throw new InvalidDataException($"Unknown WordListType '{value}'."),
        };

        public static Triage ParseTriage(string value) => value.Trim().ToLowerInvariant() switch
        {
            "black" => Triage.Black,
            "green" => Triage.Green,
            "yellow" => Triage.Yellow,
            "red" => Triage.Red,
            "gray" => Triage.Gray,
            _ => throw new InvalidDataException($"Unknown Triage '{value}'."),
        };
    }

    internal readonly record struct AccessRights(bool CanRead, bool CanWrite, bool CanModify)
    {
        public bool HasAnyAccess => CanRead || CanWrite || CanModify;

        public string ToShortString()
        {
            return string.Concat(
                CanRead ? "R" : string.Empty,
                CanWrite ? "W" : string.Empty,
                CanModify ? "M" : string.Empty);
        }
    }

    internal sealed class ClassifierRule
    {
        internal static readonly TimeSpan DefaultRegexTimeout = TimeSpan.FromSeconds(2);

        public RuleScope EnumerationScope { get; init; } = RuleScope.FileEnumeration;
        public string RuleName { get; init; } = "Default";
        public MatchAction MatchAction { get; init; } = MatchAction.Snaffle;
        public List<string>? RelayTargets { get; set; }
        public MatchLoc MatchLocation { get; init; } = MatchLoc.FileName;
        public MatchListType WordListType { get; init; } = MatchListType.Contains;
        public int MatchLength { get; init; }
        public string? MatchMD5 { get; init; }
        public List<string> WordList { get; init; } = [];
        public Triage Triage { get; init; } = Triage.Green;
        public IReadOnlyList<Regex> Regexes { get; set; } = [];

        public void CompileRegexes()
        {
            const RegexOptions Options = RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            var compiled = new List<Regex>(WordList.Count);
            foreach (string rawPattern in WordList)
            {
                compiled.Add(new Regex(FormatPattern(rawPattern, WordListType), Options, DefaultRegexTimeout));
            }

            Regexes = compiled;
        }

        private static string FormatPattern(string pattern, MatchListType listType) => listType switch
        {
            MatchListType.Exact => $"^{pattern}$",
            MatchListType.StartsWith => $"^{pattern}",
            MatchListType.EndsWith => $"{pattern}$",
            _ => pattern,
        };
    }

    internal sealed class PreparedRuleSet
    {
        private const string SqlBakExtension = ".bak";

        private readonly IReadOnlyList<ClassifierRule> _unfilteredExtensionRules;
        private readonly IReadOnlyList<ClassifierRule> _unfilteredSpecificNameRules;
        private readonly ConcurrentDictionary<string, bool> _extensionCache = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<ClassifierRule> AllRules { get; }
        public IReadOnlyList<ClassifierRule> ShareRules { get; }
        public IReadOnlyList<ClassifierRule> DirectoryRules { get; }
        public IReadOnlyList<ClassifierRule> FileRules { get; }
        public IReadOnlyList<ClassifierRule> ContentRules { get; }
        public IReadOnlyList<ClassifierRule> PostMatchRules { get; }
        public IReadOnlyDictionary<string, ClassifierRule> ByName { get; }

        private PreparedRuleSet(
            IReadOnlyList<ClassifierRule> filtered,
            IReadOnlyDictionary<string, ClassifierRule> byName,
            IReadOnlyList<ClassifierRule> unfiltered)
        {
            AllRules = filtered;
            ByName = byName;
            ShareRules = SelectScope(filtered, RuleScope.ShareEnumeration);
            DirectoryRules = SelectScope(filtered, RuleScope.DirectoryEnumeration);
            FileRules = SelectScope(filtered, RuleScope.FileEnumeration);
            ContentRules = SelectScope(filtered, RuleScope.ContentsEnumeration);
            PostMatchRules = SelectScope(filtered, RuleScope.PostMatch);
            _unfilteredExtensionRules = unfiltered
                .Where(rule => rule.EnumerationScope == RuleScope.FileEnumeration && rule.MatchLocation == MatchLoc.FileExtension)
                .ToList();
            _unfilteredSpecificNameRules = unfiltered
                .Where(rule => rule.EnumerationScope == RuleScope.FileEnumeration
                    && rule.MatchLocation == MatchLoc.FileName
                    && rule.WordListType != MatchListType.Contains)
                .ToList();
        }

        public bool IsKnownExtension(string extension)
        {
            if (string.IsNullOrEmpty(extension) || extension.Equals(SqlBakExtension, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return _extensionCache.GetOrAdd(extension, static (ext, rules) => MatchesAnyRule(rules, ext), _unfilteredExtensionRules);
        }

        public bool MatchesSpecificFileName(string fileName)
        {
            if (string.IsNullOrEmpty(fileName))
            {
                return false;
            }

            return MatchesAnyRule(_unfilteredSpecificNameRules, fileName);
        }

        private static bool MatchesAnyRule(IReadOnlyList<ClassifierRule> rules, string input)
        {
            foreach (ClassifierRule rule in rules)
            {
                if (RuleMatcher.MatchText(rule, input, 0) is not null)
                {
                    return true;
                }
            }

            return false;
        }

        public static PreparedRuleSet Build(IEnumerable<ClassifierRule> rawRules, int interestLevel)
        {
            ArgumentNullException.ThrowIfNull(rawRules);
            var materialized = rawRules.ToList();
            var allLookup = BuildNameLookup(materialized);
            PrepareAndValidateRules(materialized, allLookup);

            var filtered = materialized
                .Where(rule => IsInteresting(rule, allLookup, interestLevel))
                .ToList();

            // Build ByName from filtered rules so relayed targets below interestLevel are never evaluated.
            var filteredLookup = BuildNameLookup(filtered);
            return new PreparedRuleSet(filtered, filteredLookup, materialized);
        }

        public static int TriageSeverity(Triage triage) => triage switch
        {
            Triage.Green => 0,
            Triage.Yellow => 1,
            Triage.Red => 2,
            Triage.Black => 3,
            _ => -1,
        };

        private static void PrepareAndValidateRules(
            List<ClassifierRule> rules,
            IReadOnlyDictionary<string, ClassifierRule> allLookup)
        {
            foreach (ClassifierRule rule in rules)
            {
                if (rule.RelayTargets is not null)
                {
                    rule.RelayTargets = rule.RelayTargets
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }

                ValidateRelayTargets(rule, allLookup);
                rule.CompileRegexes();
            }
        }

        private static void ValidateRelayTargets(
            ClassifierRule rule,
            IReadOnlyDictionary<string, ClassifierRule> allLookup)
        {
            if (rule.MatchAction != MatchAction.Relay || rule.RelayTargets is null)
            {
                return;
            }

            foreach (string target in rule.RelayTargets)
            {
                if (!allLookup.ContainsKey(target))
                {
                    throw new InvalidOperationException($"Rule '{rule.RuleName}' relays to unknown rule '{target}'.");
                }
            }
        }

        private static IReadOnlyList<ClassifierRule> SelectScope(
            IReadOnlyList<ClassifierRule> rules,
            RuleScope scope)
        {
            return rules
                .Where(rule => rule.EnumerationScope == scope)
                .OrderBy(rule => rule.MatchAction)
                .ToList();
        }

        private static Dictionary<string, ClassifierRule> BuildNameLookup(List<ClassifierRule> rules)
        {
            var map = new Dictionary<string, ClassifierRule>(StringComparer.OrdinalIgnoreCase);
            foreach (ClassifierRule rule in rules)
            {
                map[rule.RuleName] = rule;
            }

            return map;
        }

        private static bool IsInteresting(
            ClassifierRule rule,
            IReadOnlyDictionary<string, ClassifierRule> lookup,
            int interestLevel)
        {
            if (rule.MatchAction == MatchAction.Discard)
            {
                return true;
            }

            if (rule.MatchAction == MatchAction.Relay)
            {
                return HasInterestingTarget(rule, lookup, interestLevel);
            }

            return TriageSeverity(rule.Triage) >= interestLevel;
        }

        private static bool HasInterestingTarget(
            ClassifierRule rule,
            IReadOnlyDictionary<string, ClassifierRule> lookup,
            int interestLevel)
        {
            if (rule.RelayTargets is null || rule.RelayTargets.Count == 0)
            {
                return false;
            }

            foreach (string target in rule.RelayTargets)
            {
                if (lookup.TryGetValue(target, out ClassifierRule? targetRule)
                    && TriageSeverity(targetRule.Triage) >= interestLevel)
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal sealed record ScanFinding(
        FindingKind Kind,
        Triage Triage,
        string RuleName,
        AccessRights Access,
        string Path)
    {
        public long SizeBytes { get; init; }
        public DateTime LastWriteUtc { get; init; }
        public string MatchedText { get; init; } = string.Empty;
        public string Context { get; init; } = string.Empty;
        public string? AlternativePath { get; init; }
    }

    internal sealed class FolderTriageOptions
    {
        public const long DefaultMaxGrepBytes = 1_000_000;
        public const int DefaultContextBytes = 200;
        public const int MaxContextBytes = 65_536;
        public const int DefaultThreads = 8;
        public const int MinThreads = 1;
        public const int MaxThreadCount = 64;
        public const int MinInterestLevel = 0;
        public const int MaxInterestLevel = 3;

        public List<string> Targets { get; init; } = [];
        public bool RootsOnly { get; init; }
        public bool LogDeniedTargets { get; init; }
        public int InterestLevel { get; init; }
        public long MaxGrepBytes { get; init; } = DefaultMaxGrepBytes;
        public int ContextBytes { get; init; } = DefaultContextBytes;
        public int MaxThreads { get; init; } = DefaultThreads;
        public int TimeoutSeconds { get; init; }
        public string? InputListFileId { get; init; }
        public string? RulesFileId { get; init; }
        public string? DefaultRulesFileId { get; init; }
    }
}

namespace Agent
{
    internal sealed class FolderTriageFindingOutput
    {
        [JsonPropertyName("kind")]
        public string Kind { get; set; } = string.Empty;

        [JsonPropertyName("triage")]
        public string Triage { get; set; } = string.Empty;

        [JsonPropertyName("rule")]
        public string Rule { get; set; } = string.Empty;

        [JsonPropertyName("access")]
        public string Access { get; set; } = string.Empty;

        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        [JsonPropertyName("alternative_path")]
        public string? AlternativePath { get; set; }

        [JsonPropertyName("size_bytes")]
        public long SizeBytes { get; set; }

        [JsonPropertyName("last_write_utc")]
        public string? LastWriteUtc { get; set; }

        [JsonPropertyName("matched")]
        public string? Matched { get; set; }

        [JsonPropertyName("context")]
        public string? Context { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(FolderTriageFindingOutput))]
    internal partial class FolderTriageJsonContext : JsonSerializerContext
    {
    }
}
