using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Agent.Models
{
    /// <summary>
    /// Reflection-based JSON for types that have no source-generated context. Goes through the original
    /// property names, so obfuscated builds keep the names Mythic expects. System.Text.Json has no global
    /// hook for this, which is why call sites use this class instead of the default overloads.
    /// </summary>
    public static class WireJson
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { AgentBuildSeed.RestoreJsonNames } },
        };

        public static T? Deserialize<T>(string json)
        {
            return JsonSerializer.Deserialize<T>(json, Options);
        }

        public static string Serialize<T>(T value)
        {
            return JsonSerializer.Serialize(value, Options);
        }
    }
}
