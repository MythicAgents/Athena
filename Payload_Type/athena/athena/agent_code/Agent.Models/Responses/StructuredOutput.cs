using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agent.Models
{
    /// <summary>
    /// Standard structured error payload serialized into <c>user_output</c> when a command fails.
    /// </summary>
    public sealed class ErrorOutput
    {
        [JsonPropertyName("error")]
        public string Error { get; set; } = string.Empty;

        [JsonPropertyName("code")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Code { get; set; }
    }

    /// <summary>
    /// Shared NDJSON chunk payload for streaming text output (e.g. stdout/stderr/watch lines).
    /// </summary>
    public sealed class StreamOutputChunk
    {
        [JsonPropertyName("stream")]
        public string Stream { get; set; } = "stdout";

        [JsonPropertyName("text")]
        public string Text { get; set; } = string.Empty;
    }

    /// <summary>
    /// Structured result payload for built-in <c>load</c> commands.
    /// </summary>
    public sealed class LoadResultOutput
    {
        [JsonPropertyName("command")]
        public string Command { get; set; } = string.Empty;

        [JsonPropertyName("loaded")]
        public bool Loaded { get; set; }

        [JsonPropertyName("error")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Error { get; set; }
    }

    /// <summary>
    /// Structured result payload for built-in <c>load-assembly</c> commands.
    /// </summary>
    public sealed class LoadAssemblyResultOutput
    {
        [JsonPropertyName("loaded")]
        public bool Loaded { get; set; }

        [JsonPropertyName("error")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Error { get; set; }
    }

    /// <summary>
    /// Structured token list entry shared by token managers and the <c>token</c> plugin.
    /// </summary>
    public sealed class TokenListItemOutput
    {
        [JsonPropertyName("token_id")]
        public int TokenId { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("user")]
        public string User { get; set; } = string.Empty;
    }

    /// <summary>
    /// Structured token creation/steal output shared by token managers and the <c>token</c> plugin.
    /// </summary>
    public sealed class TokenActionOutput
    {
        [JsonPropertyName("action")]
        public string Action { get; set; } = string.Empty;

        [JsonPropertyName("token_id")]
        public int TokenId { get; set; }

        [JsonPropertyName("user")]
        public string User { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("process_id")]
        public int ProcessId { get; set; }

        [JsonPropertyName("handle")]
        public long Handle { get; set; }
    }

    /// <summary>
    /// Structured profile entry emitted by built-in <c>list-profiles</c>.
    /// </summary>
    public sealed class ProfileStatusOutput
    {
        [JsonPropertyName("index")]
        public int Index { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("active")]
        public bool Active { get; set; }
    }

    /// <summary>
    /// Structured result payload emitted by built-in <c>switch-profile</c>.
    /// </summary>
    public sealed class ProfileSwitchOutput
    {
        [JsonPropertyName("previous_index")]
        public int PreviousIndex { get; set; }

        [JsonPropertyName("previous_profile")]
        public string PreviousProfile { get; set; } = string.Empty;

        [JsonPropertyName("active_index")]
        public int ActiveIndex { get; set; }

        [JsonPropertyName("active_profile")]
        public string ActiveProfile { get; set; } = string.Empty;

        [JsonPropertyName("switched")]
        public bool Switched { get; set; }
    }

    /// <summary>
    /// Lightweight post-execution event record carried in <c>TaskResponse.process_response</c>
    /// for server-side audit/artifact logging.
    /// </summary>
    public sealed class ProcessEvent
    {
        [JsonPropertyName("a")]
        public string Action { get; set; } = string.Empty;

        [JsonPropertyName("m")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("h")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Host { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(ErrorOutput))]
    [JsonSerializable(typeof(StreamOutputChunk))]
    [JsonSerializable(typeof(LoadResultOutput))]
    [JsonSerializable(typeof(LoadAssemblyResultOutput))]
    [JsonSerializable(typeof(TokenListItemOutput))]
    [JsonSerializable(typeof(List<TokenListItemOutput>))]
    [JsonSerializable(typeof(TokenActionOutput))]
    [JsonSerializable(typeof(ProfileStatusOutput))]
    [JsonSerializable(typeof(List<ProfileStatusOutput>))]
    [JsonSerializable(typeof(ProfileSwitchOutput))]
    [JsonSerializable(typeof(ProcessEvent))]
    [JsonSerializable(typeof(Dictionary<string, string>))]
    public partial class StructuredOutputJsonContext : JsonSerializerContext
    {
    }
}
