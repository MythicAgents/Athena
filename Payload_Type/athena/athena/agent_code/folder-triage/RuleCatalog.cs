using System.Text.Json;

namespace folder_triage
{
    internal sealed class RuleCatalog
    {
        public IReadOnlyList<ClassifierRule> Rules { get; }
        public IReadOnlyList<string>? CertPasswords { get; }

        public RuleCatalog(IReadOnlyList<ClassifierRule> rules, IReadOnlyList<string>? certPasswords)
        {
            ArgumentNullException.ThrowIfNull(rules);
            Rules = rules;
            CertPasswords = certPasswords;
        }

        public List<ClassifierRule> CloneRules()
        {
            var copy = new List<ClassifierRule>(Rules.Count);
            foreach (ClassifierRule rule in Rules)
            {
                copy.Add(new ClassifierRule
                {
                    EnumerationScope = rule.EnumerationScope,
                    RuleName = rule.RuleName,
                    MatchAction = rule.MatchAction,
                    RelayTargets = rule.RelayTargets is null ? null : new List<string>(rule.RelayTargets),
                    MatchLocation = rule.MatchLocation,
                    WordListType = rule.WordListType,
                    MatchLength = rule.MatchLength,
                    MatchMD5 = rule.MatchMD5,
                    WordList = new List<string>(rule.WordList),
                    Triage = rule.Triage,
                });
            }

            return copy;
        }

        public static RuleCatalog Parse(string json)
        {
            ArgumentNullException.ThrowIfNull(json);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                return new RuleCatalog(ParseRulesArray(root), certPasswords: null);
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                return ParseCatalogObject(root);
            }

            throw new InvalidDataException("Rule JSON must contain a top-level array or catalog object.");
        }

        private static RuleCatalog ParseCatalogObject(JsonElement root)
        {
            if (!TryGetPropertyIgnoreCase(root, "rules", out JsonElement rulesEl) || rulesEl.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("Rule catalog object must contain a 'rules' array.");
            }

            List<ClassifierRule> rules = ParseRulesArray(rulesEl);
            List<string>? passwords = TryGetStringArray(root, "passwords");
            return new RuleCatalog(rules, passwords);
        }

        private static List<ClassifierRule> ParseRulesArray(JsonElement arrayElement)
        {
            var rules = new List<ClassifierRule>();
            foreach (JsonElement item in arrayElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException("Each rule entry must be a JSON object.");
                }

                rules.Add(ParseRuleObject(item));
            }

            return rules;
        }

        private static ClassifierRule ParseRuleObject(JsonElement obj)
        {
            string? ruleName = TryGetString(obj, "RuleName");
            if (string.IsNullOrWhiteSpace(ruleName))
            {
                throw new InvalidDataException("Rule entry is missing 'RuleName'.");
            }

            string? scopeText = TryGetString(obj, "EnumerationScope");
            string? actionText = TryGetString(obj, "MatchAction");
            string? locText = TryGetString(obj, "MatchLocation");
            string? listTypeText = TryGetString(obj, "WordListType");
            string? triageText = TryGetString(obj, "Triage");

            return new ClassifierRule
            {
                EnumerationScope = scopeText is null ? RuleScope.FileEnumeration : EnumWireNames.ParseRuleScope(scopeText),
                RuleName = ruleName,
                MatchAction = actionText is null ? MatchAction.Snaffle : EnumWireNames.ParseMatchAction(actionText),
                RelayTargets = TryGetStringArray(obj, "RelayTargets"),
                MatchLocation = locText is null ? MatchLoc.FileName : EnumWireNames.ParseMatchLoc(locText),
                WordListType = listTypeText is null ? MatchListType.Contains : EnumWireNames.ParseMatchListType(listTypeText),
                MatchLength = TryGetInt(obj, "MatchLength"),
                MatchMD5 = TryGetString(obj, "MatchMD5"),
                WordList = TryGetStringArray(obj, "WordList") ?? [],
                Triage = triageText is null ? Triage.Green : EnumWireNames.ParseTriage(triageText),
            };
        }

        private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
        {
            foreach (JsonProperty prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }

            value = default;
            return false;
        }

        private static string? TryGetString(JsonElement obj, string name)
        {
            if (!TryGetPropertyIgnoreCase(obj, name, out JsonElement val) || val.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (val.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException($"Rule property '{name}' must be a string.");
            }

            return val.GetString();
        }

        private static int TryGetInt(JsonElement obj, string name)
        {
            if (!TryGetPropertyIgnoreCase(obj, name, out JsonElement val) || val.ValueKind == JsonValueKind.Null)
            {
                return 0;
            }

            if (val.ValueKind != JsonValueKind.Number || !val.TryGetInt32(out int parsed))
            {
                throw new InvalidDataException($"Rule property '{name}' must be a 32-bit integer.");
            }

            return parsed;
        }

        private static List<string>? TryGetStringArray(JsonElement obj, string name)
        {
            if (!TryGetPropertyIgnoreCase(obj, name, out JsonElement val) || val.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (val.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException($"Rule property '{name}' must be an array of strings.");
            }

            return ParseStringArray(val);
        }

        private static List<string> ParseStringArray(JsonElement arrayElement)
        {
            var result = new List<string>();
            foreach (JsonElement item in arrayElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidDataException("Array elements must be strings.");
                }

                result.Add(item.GetString() ?? string.Empty);
            }

            return result;
        }
    }
}
