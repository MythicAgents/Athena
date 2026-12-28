using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace folder_triage
{
    internal readonly record struct FileTarget(FileInfo Info, string? AltPath);
    internal readonly record struct MatchResult(string Matched, string Context);
    internal readonly record struct RuleMatchQuery(FileTarget Target, int ContextBytes, PreparedRuleSet? RuleSet);

    internal static class RuleMatcher
    {
        private const string SqlBakExtension = ".bak";
        private const char TildeBackupSuffix = '~';
        private const string SccmIniExtension = ".INI";
        private const string SccmFileHeader = "[File]";
        private const int SccmHashPrefixLength = 4;
        private static readonly string[] BackupExtensions = [".bak", ".old", ".orig", ".backup", ".bkp", ".save"];
        private static readonly HashSet<string> CommonNonDbExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".pdf",
            ".zip", ".7z", ".rar", ".tar", ".gz", ".bz2", ".xz",
            ".exe", ".dll", ".msi", ".cab", ".iso",
            ".md", ".html", ".htm", ".rtf",
        };
        private static readonly Regex SccmHashRegex = new(@"Hash=([0-9A-Fa-f]+)", RegexOptions.Compiled, ClassifierRule.DefaultRegexTimeout);

        public static string ReadFileTextShared(string path)
        {
            using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

        public static bool TryResolveSccmFile(string iniPath, string sccmBase, out FileTarget target)
        {
            target = default;
            if (!iniPath.EndsWith(SccmIniExtension, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string content = ReadFileTextShared(iniPath);
            Match match = SccmHashRegex.Match(content);
            if (!content.StartsWith(SccmFileHeader, StringComparison.Ordinal) || !match.Success)
            {
                return false;
            }

            string hash = match.Groups[1].Value;
            if (hash.Length < SccmHashPrefixLength)
            {
                return false;
            }

            string realPath = Path.Combine(sccmBase, "FileLib", hash[..SccmHashPrefixLength], hash);
            string altPath = iniPath[..^SccmIniExtension.Length];
            target = new FileTarget(new FileInfo(realPath), altPath);
            return true;
        }

        public static bool TryMatchRuleInput(
            ClassifierRule rule,
            RuleMatchQuery query,
            out MatchResult? match)
        {
            match = null;
            if (rule.MatchLocation == MatchLoc.FileLength)
            {
                return query.Target.Info.Length == rule.MatchLength;
            }

            if (rule.MatchLocation is MatchLoc.FileName or MatchLoc.FilePath)
            {
                match = MatchNameOrPath(rule, query);
                return match is not null;
            }

            string input = GetExtensionInput(query.Target, query.RuleSet);
            if (string.IsNullOrEmpty(input))
            {
                return false;
            }

            match = MatchText(rule, input, query.ContextBytes);
            return match is not null;
        }

        public static MatchResult? EvaluateContent(
            ClassifierRule rule,
            FileTarget target,
            FolderTriageOptions options,
            ref string? cachedContent)
        {
            if (target.Info.Length > options.MaxGrepBytes)
            {
                return null;
            }

            return rule.MatchLocation switch
            {
                MatchLoc.FileContentAsString => MatchText(rule, cachedContent ??= ReadFileTextShared(target.Info.FullName), options.ContextBytes),
                MatchLoc.FileLength => target.Info.Length == rule.MatchLength
                    ? new MatchResult(target.Info.Length.ToString(), string.Empty)
                    : null,
                MatchLoc.FileMD5 => MatchMd5(rule, target.Info),
                _ => null,
            };
        }

        public static MatchResult? MatchText(ClassifierRule rule, string input, int contextBytes)
        {
            foreach (Regex regex in rule.Regexes)
            {
                Match? found = SafeMatch(regex, input);
                if (found is null || !found.Success)
                {
                    continue;
                }

                return new MatchResult(regex.ToString(), BuildContext(input, found.Index, contextBytes));
            }

            return null;
        }

        private static Match? SafeMatch(Regex regex, string input)
        {
            try
            {
                return regex.Match(input);
            }
            catch (RegexMatchTimeoutException)
            {
                return null;
            }
        }

        public static Triage PickHigherTriage(Triage first, Triage? second)
        {
            if (second is null)
            {
                return first;
            }

            return PreparedRuleSet.TriageSeverity(second.Value) > PreparedRuleSet.TriageSeverity(first)
                ? second.Value
                : first;
        }

        private static MatchResult? MatchMd5(ClassifierRule rule, FileInfo info)
        {
            if (string.IsNullOrEmpty(rule.MatchMD5))
            {
                return null;
            }

            using FileStream stream = File.Open(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            string hash = Convert.ToHexString(MD5.HashData(stream));
            return string.Equals(hash, rule.MatchMD5, StringComparison.OrdinalIgnoreCase)
                ? new MatchResult(hash, string.Empty)
                : null;
        }

        private static MatchResult? MatchNameOrPath(ClassifierRule rule, RuleMatchQuery query)
        {
            string raw = rule.MatchLocation == MatchLoc.FileName
                ? (query.Target.AltPath is null ? query.Target.Info.Name : Path.GetFileName(query.Target.AltPath))
                : (query.Target.AltPath ?? query.Target.Info.FullName);

            if (string.IsNullOrEmpty(raw))
            {
                return null;
            }

            string candidate = TryStripBackupSuffix(raw, out string unwrapped, out _) ? unwrapped : raw;
            MatchResult? match = MatchText(rule, candidate, query.ContextBytes);
            if (match is not null || string.Equals(candidate, raw, StringComparison.Ordinal))
            {
                return match;
            }

            return MatchText(rule, raw, query.ContextBytes);
        }

        private static string GetExtensionInput(FileTarget target, PreparedRuleSet? ruleSet)
        {
            string name = target.AltPath is null ? target.Info.Name : Path.GetFileName(target.AltPath);
            string ext = target.AltPath is null ? target.Info.Extension : Path.GetExtension(target.AltPath);
            return ResolveEffectiveExtension(name, ext, ruleSet);
        }

        internal static bool TryStripBackupSuffix(string pathOrName, out string unwrapped, out string removedSuffix)
        {
            unwrapped = pathOrName;
            removedSuffix = string.Empty;
            if (string.IsNullOrEmpty(pathOrName))
            {
                return false;
            }

            int sepIndex = pathOrName.LastIndexOfAny(['\\', '/']);
            int leafLength = pathOrName.Length - (sepIndex + 1);
            if (leafLength > 1 && pathOrName[^1] == TildeBackupSuffix)
            {
                unwrapped = pathOrName[..^1];
                removedSuffix = "~";
                return true;
            }

            foreach (string suffix in BackupExtensions)
            {
                if (leafLength > suffix.Length && pathOrName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    unwrapped = pathOrName[..^suffix.Length];
                    removedSuffix = suffix;
                    return true;
                }
            }

            return false;
        }

        internal static string UnwrapBackupFileName(string fileName)
        {
            return TryStripBackupSuffix(fileName, out string unwrapped, out _) ? unwrapped : fileName;
        }

        internal static string ResolveEffectiveExtension(string rawName, string rawExt, PreparedRuleSet? ruleSet = null)
        {
            if (!TryStripBackupSuffix(rawName, out string unwrappedName, out string removedSuffix))
            {
                return rawExt;
            }

            string innerExt = Path.GetExtension(unwrappedName);
            if (!removedSuffix.Equals(SqlBakExtension, StringComparison.OrdinalIgnoreCase))
            {
                return innerExt.Length > 0 ? innerExt : string.Empty;
            }

            return IsRecognizedWrappedTarget(unwrappedName, innerExt, ruleSet) ? innerExt : SqlBakExtension;
        }

        private static bool IsRecognizedWrappedTarget(string unwrappedName, string innerExt, PreparedRuleSet? ruleSet)
        {
            if (ruleSet is not null)
            {
                return ruleSet.IsKnownExtension(innerExt)
                    || CommonNonDbExtensions.Contains(innerExt)
                    || ruleSet.MatchesSpecificFileName(unwrappedName);
            }

            return innerExt.Length > 1 && !IsAllAsciiDigits(innerExt.AsSpan(1));
        }

        private static bool IsAllAsciiDigits(ReadOnlySpan<char> value)
        {
            if (value.IsEmpty)
            {
                return false;
            }

            foreach (char ch in value)
            {
                if (!char.IsAsciiDigit(ch))
                {
                    return false;
                }
            }

            return true;
        }

        private static string BuildContext(string input, int foundIndex, int contextBytes)
        {
            if (contextBytes <= 0)
            {
                return string.Empty;
            }

            int window = contextBytes * 2;
            string slice = input.Length <= window
                ? input
                : input.Substring(
                    Math.Max(0, foundIndex - contextBytes),
                    Math.Min(window, input.Length - Math.Max(0, foundIndex - contextBytes)));
            return SanitizeLine(slice);
        }

        private static string SanitizeLine(string text)
        {
            var sb = new StringBuilder(text.Length);
            foreach (char ch in text)
            {
                if (ch is '\r' or '\n' or '\t')
                {
                    sb.Append(' ');
                    continue;
                }

                if (!char.IsControl(ch))
                {
                    sb.Append(ch);
                }
            }

            return sb.ToString();
        }
    }
}
