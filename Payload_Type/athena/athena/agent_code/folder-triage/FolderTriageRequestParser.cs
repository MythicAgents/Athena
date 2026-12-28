using System.Globalization;
using System.Text.Json;
using Agent.Utilities;

namespace folder_triage
{
    internal static class FolderTriageRequestParser
    {
        private const int MinRootLength = 4;

        public static bool TryParse(
            string rawParameters,
            out FolderTriageOptions? options,
            out string? error,
            out string? errorCode)
        {
            options = null;
            error = null;
            errorCode = null;

            if (string.IsNullOrWhiteSpace(rawParameters))
            {
                error = "At least one folder or share target is required.";
                errorCode = "invalid_arguments";
                return false;
            }

            if (!TryParseJsonObject(rawParameters, out Dictionary<string, JsonElement>? fields, out error))
            {
                errorCode = "invalid_arguments";
                return false;
            }

            return TryBuildOptions(fields!, out options, out error, out errorCode);
        }

        private static bool TryParseJsonObject(
            string rawParameters,
            out Dictionary<string, JsonElement>? fields,
            out string? error)
        {
            fields = null;
            error = null;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(rawParameters);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = "Parameters must be a JSON object.";
                    return false;
                }

                var map = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    map[prop.Name] = prop.Value.Clone();
                }

                fields = map;
                return true;
            }
            catch (JsonException ex)
            {
                error = $"Failed to parse parameters: {ex.Message}";
                return false;
            }
        }

        private static bool TryBuildOptions(
            IReadOnlyDictionary<string, JsonElement> fields,
            out FolderTriageOptions? options,
            out string? error,
            out string? errorCode)
        {
            options = null;
            errorCode = null;

            if (!TryReadOptionalFileId(fields, "inputlist", out string? inputListFileId, out error))
            {
                errorCode = "invalid_arguments";
                return false;
            }

            if (!TryParseTargets(fields, inputListFileId, out List<string> targets, out error))
            {
                errorCode = "invalid_arguments";
                return false;
            }

            if (!TryParseOptionalSettings(fields, out OptionalSettings settings, out error, out errorCode))
            {
                return false;
            }

            options = new FolderTriageOptions
            {
                Targets = targets,
                RootsOnly = settings.RootsOnly,
                LogDeniedTargets = settings.LogDeniedTargets,
                InterestLevel = settings.InterestLevel,
                MaxGrepBytes = settings.MaxGrepBytes,
                ContextBytes = settings.ContextBytes,
                MaxThreads = settings.MaxThreads,
                TimeoutSeconds = settings.TimeoutSeconds,
                InputListFileId = inputListFileId,
                RulesFileId = settings.RulesFileId,
                DefaultRulesFileId = settings.DefaultRulesFileId,
            };
            return true;
        }

        private static bool TryParseOptionalSettings(
            IReadOnlyDictionary<string, JsonElement> fields,
            out OptionalSettings settings,
            out string? error,
            out string? errorCode)
        {
            settings = default;
            errorCode = null;

            if (!TryReadBool(fields, "roots_only", false, out bool rootsOnly, out error)
                || !TryReadBool(fields, "denied", false, out bool denied, out error))
            {
                errorCode = "invalid_arguments";
                return false;
            }

            if (!TryReadInt(fields, "interest", 0, FolderTriageOptions.MinInterestLevel, FolderTriageOptions.MaxInterestLevel, out int interest, out error))
            {
                errorCode = "invalid_interest";
                return false;
            }

            if (!TryReadLong(fields, "max_grep_size", FolderTriageOptions.DefaultMaxGrepBytes, 0, out long maxGrepBytes, out error))
            {
                errorCode = "invalid_max_grep_size";
                return false;
            }

            if (!TryReadInt(fields, "context", FolderTriageOptions.DefaultContextBytes, 0, FolderTriageOptions.MaxContextBytes, out int contextBytes, out error))
            {
                errorCode = "invalid_context";
                return false;
            }

            if (!TryReadInt(fields, "threads", FolderTriageOptions.DefaultThreads, FolderTriageOptions.MinThreads, FolderTriageOptions.MaxThreadCount, out int maxThreads, out error))
            {
                errorCode = "invalid_threads";
                return false;
            }

            if (!TryReadInt(fields, "timeout", 0, 0, int.MaxValue, out int timeoutSeconds, out error))
            {
                errorCode = "invalid_timeout";
                return false;
            }

            if (!TryReadOptionalFileId(fields, "rules_file", out string? rulesFileId, out error)
                || !TryReadOptionalFileId(fields, "default_rules_file", out string? defaultRulesFileId, out error))
            {
                errorCode = "invalid_rules";
                return false;
            }

            settings = new OptionalSettings(rootsOnly, denied, interest, maxGrepBytes, contextBytes, maxThreads, timeoutSeconds, rulesFileId, defaultRulesFileId);
            return true;
        }

        public static void AppendTargetsFromBytes(byte[] rawBytes, List<string> targets)
        {
            ArgumentNullException.ThrowIfNull(rawBytes);
            ArgumentNullException.ThrowIfNull(targets);

            var seen = new HashSet<string>(targets, StringComparer.OrdinalIgnoreCase);
            string text = Misc.GetEncoding(rawBytes).GetString(rawBytes);
            foreach (string line in text.Split(["\r\n", "\n"], StringSplitOptions.None))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                {
                    continue;
                }

                AddTarget(trimmed, targets, seen);
            }
        }

        private static bool TryParseTargets(
            IReadOnlyDictionary<string, JsonElement> fields,
            string? inputListFileId,
            out List<string> targets,
            out string? error)
        {
            targets = [];
            error = null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!TryAppendTargetsArray(fields, targets, seen, out error))
            {
                return false;
            }

            if (targets.Count == 0 && string.IsNullOrEmpty(inputListFileId))
            {
                error = "At least one folder or share target is required.";
                return false;
            }

            return true;
        }

        private static bool TryAppendTargetsArray(
            IReadOnlyDictionary<string, JsonElement> fields,
            List<string> targets,
            HashSet<string> seen,
            out string? error)
        {
            error = null;
            if (!fields.TryGetValue("targets", out JsonElement element) || element.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            if (element.ValueKind != JsonValueKind.Array)
            {
                error = "Parameter 'targets' must be an array of strings.";
                return false;
            }

            foreach (JsonElement item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                if (item.ValueKind != JsonValueKind.String)
                {
                    error = "All elements in 'targets' must be strings.";
                    return false;
                }

                AddTarget(item.GetString()!, targets, seen);
            }

            return true;
        }

        private static void AddTarget(string raw, List<string> targets, HashSet<string> seen)
        {
            string trimmed = raw.Trim();
            if (trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
            {
                trimmed += @"\";
            }

            string normalized = trimmed.Length > MinRootLength ? trimmed.TrimEnd('\\') : trimmed;
            if (normalized.Length > 0 && seen.Add(normalized))
            {
                targets.Add(normalized);
            }
        }

        private static bool TryReadOptionalFileId(
            IReadOnlyDictionary<string, JsonElement> fields,
            string key,
            out string? fileId,
            out string? error)
        {
            fileId = null;
            error = null;

            if (!fields.TryGetValue(key, out JsonElement val) || val.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            if (val.ValueKind != JsonValueKind.String)
            {
                error = $"Parameter '{key}' must be a string.";
                return false;
            }

            string trimmed = (val.GetString() ?? string.Empty).Trim();
            fileId = trimmed.Length == 0 ? null : trimmed;
            return true;
        }

        private static bool TryReadBool(
            IReadOnlyDictionary<string, JsonElement> fields,
            string key,
            bool defaultValue,
            out bool value,
            out string? error)
        {
            value = defaultValue;
            error = null;
            if (!fields.TryGetValue(key, out JsonElement element) || element.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            if (element.ValueKind == JsonValueKind.True)
            {
                value = true;
                return true;
            }

            if (element.ValueKind == JsonValueKind.False)
            {
                value = false;
                return true;
            }

            if (element.ValueKind == JsonValueKind.String && bool.TryParse(element.GetString(), out bool parsed))
            {
                value = parsed;
                return true;
            }

            error = $"Invalid boolean value for '{key}'.";
            return false;
        }

        private static bool TryReadInt(
            IReadOnlyDictionary<string, JsonElement> fields,
            string key,
            int defaultValue,
            int min,
            int max,
            out int value,
            out string? error)
        {
            value = defaultValue;
            error = null;
            if (!fields.TryGetValue(key, out JsonElement element) || element.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            string text = element.ToString();
            if (string.IsNullOrWhiteSpace(text))
            {
                return true;
            }

            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < min || parsed > max)
            {
                error = $"Invalid value '{text}' for '{key}' (expected {min}..{max}).";
                return false;
            }

            value = parsed;
            return true;
        }

        private static bool TryReadLong(
            IReadOnlyDictionary<string, JsonElement> fields,
            string key,
            long defaultValue,
            long min,
            out long value,
            out string? error)
        {
            value = defaultValue;
            error = null;
            if (!fields.TryGetValue(key, out JsonElement element) || element.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            string text = element.ToString();
            if (string.IsNullOrWhiteSpace(text))
            {
                return true;
            }

            if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) || parsed < min)
            {
                error = $"Invalid value '{text}' for '{key}' (expected integer >= {min}).";
                return false;
            }

            value = parsed;
            return true;
        }

        private readonly record struct OptionalSettings(
            bool RootsOnly,
            bool LogDeniedTargets,
            int InterestLevel,
            long MaxGrepBytes,
            int ContextBytes,
            int MaxThreads,
            int TimeoutSeconds,
            string? RulesFileId,
            string? DefaultRulesFileId);
    }
}
