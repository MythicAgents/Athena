using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agent.ShellInternal
{
    internal sealed class ShellArgs
    {
        public const int DefaultCols = 120;
        public const int DefaultRows = 30;
        public const int MinDimension = 1;
        public const int MaxDimension = 1000;

        [JsonPropertyName("shell")]
        public string? Shell { get; set; }

        [JsonPropertyName("cols")]
        public int? Cols { get; set; }

        [JsonPropertyName("rows")]
        public int? Rows { get; set; }

        public (short Cols, short Rows) ResolveDimensions()
        {
            int cols = Cols ?? DefaultCols;
            int rows = Rows ?? DefaultRows;
            return ((short)cols, (short)rows);
        }

        public static bool TryParse(string? rawParameters, out ShellArgs args, out string error)
        {
            args = new ShellArgs();
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(rawParameters))
            {
                return true;
            }

            ShellArgs? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize(rawParameters, ShellArgsJsonContext.Default.ShellArgs);
            }
            catch (JsonException ex)
            {
                error = $"Failed to parse shell arguments: {ex.Message}";
                return false;
            }

            if (parsed is null)
            {
                error = "Shell arguments must be a JSON object.";
                return false;
            }

            if (!IsValidDimension(parsed.Cols, "cols", out error) ||
                !IsValidDimension(parsed.Rows, "rows", out error))
            {
                return false;
            }

            args = parsed;
            return true;
        }

        private static bool IsValidDimension(int? value, string name, out string error)
        {
            error = string.Empty;
            if (!value.HasValue)
            {
                return true;
            }

            if (value.Value < MinDimension || value.Value > MaxDimension)
            {
                error = $"Invalid '{name}' value {value.Value}: expected an integer between {MinDimension} and {MaxDimension}.";
                return false;
            }

            return true;
        }
    }

    [JsonSourceGenerationOptions(
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString)]
    [JsonSerializable(typeof(ShellArgs))]
    internal partial class ShellArgsJsonContext : JsonSerializerContext
    {
    }
}
