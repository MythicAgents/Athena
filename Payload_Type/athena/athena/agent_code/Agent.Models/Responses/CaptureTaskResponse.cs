using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agent.Models
{
    public sealed class ReportedCredential
    {
        [JsonPropertyName("credential_type")]
        public string CredentialType { get; set; } = string.Empty;

        [JsonPropertyName("account")]
        public string Account { get; set; } = string.Empty;

        [JsonPropertyName("realm")]
        public string Realm { get; set; } = string.Empty;

        [JsonPropertyName("credential")]
        public string Credential { get; set; } = string.Empty;

        [JsonPropertyName("comment")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Comment { get; set; }

        [JsonPropertyName("metadata")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Metadata { get; set; }
    }

    public sealed class ReportedAlert
    {
        [JsonPropertyName("source")]
        public string Source { get; set; } = string.Empty;

        [JsonPropertyName("alert")]
        public string Alert { get; set; } = string.Empty;

        [JsonPropertyName("level")]
        public string Level { get; set; } = "warning";

        [JsonPropertyName("send_webhook")]
        public bool SendWebhook { get; set; } = true;

        [JsonPropertyName("webhook_alert")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? WebhookAlert { get; set; }
    }

    public sealed class CaptureMetadata
    {
        [JsonPropertyName("auth")]
        public string Auth { get; set; } = string.Empty;

        [JsonPropertyName("source")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Source { get; set; }

        [JsonPropertyName("port")]
        public int Port { get; set; }

        [JsonPropertyName("challenge")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Challenge { get; set; }

        [JsonPropertyName("client_challenge")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ClientChallenge { get; set; }

        [JsonPropertyName("timestamp")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Timestamp { get; set; }
    }

    public class CaptureTaskResponse : TaskResponse
    {
        [JsonPropertyName("credentials")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ReportedCredential>? credentials { get; set; }

        [JsonPropertyName("alerts")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ReportedAlert>? alerts { get; set; }

        public override string ToJson()
        {
            return JsonSerializer.Serialize(this, CaptureTaskResponseJsonContext.Default.CaptureTaskResponse);
        }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(CaptureTaskResponse))]
    [JsonSerializable(typeof(ReportedCredential))]
    [JsonSerializable(typeof(List<ReportedCredential>))]
    [JsonSerializable(typeof(ReportedAlert))]
    [JsonSerializable(typeof(List<ReportedAlert>))]
    [JsonSerializable(typeof(CaptureMetadata))]
    [JsonSerializable(typeof(Dictionary<string, string>))]
    public partial class CaptureTaskResponseJsonContext : JsonSerializerContext
    {
    }
}
