using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Strategies.DecisionAnalysis;

namespace Meridian;

/// <summary>Runs a local study without starting the workstation, loading credentials or opening a book.</summary>
internal static class DecisionStudyCli
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private const string Usage = "Usage: Meridian --decision-study <file.json>\n" +
        "See docs/examples/decision-studies/scenario.json for a complete input.";

    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new ExplicitOffsetConverter() },
        WriteIndented = true
    };

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken ct = default)
    {
        if (args is ["--decision-study", "--help"])
        {
            await output.WriteLineAsync(Usage);
            return 0;
        }

        if (args is not ["--decision-study", var path] || string.IsNullOrWhiteSpace(path) || path.StartsWith('-'))
        {
            await error.WriteLineAsync(Usage);
            return 2;
        }

        try
        {
            await using var file = File.OpenRead(path);
            var length = file.CanSeek ? file.Length : 0;
            if (length is <= 0 or > MaxBytes)
                throw new ArgumentException("Provide a nonempty JSON file of at most 8 MiB.");

            var bytes = new byte[(int)length];
            await file.ReadExactlyAsync(bytes, ct);
            if (file.ReadByte() != -1)
                throw new IOException("The study changed during the read.");

            var input = JsonSerializer.Deserialize<DecisionStudy>(bytes, Options)
                ?? throw new JsonException("A study object is required.");
            var report = DecisionStudyCalculator.Evaluate(input);
            await output.WriteLineAsync(JsonSerializer.Serialize(report, Options));
            return 0;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            await error.WriteLineAsync($"Study rejected: {ex.Message}");
            return 2;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            await error.WriteLineAsync($"Cannot read study: {ex.Message}");
            return 7;
        }
    }

    // Default System.Text.Json parsing can assume the machine's local time zone.
    private sealed class ExplicitOffsetConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out var instant))
            {
                var text = reader.GetString()!;
                if (text.EndsWith('Z') || (text.Length >= 6 && text[^6] is '+' or '-' && text[^3] == ':'))
                    return instant;
            }
            throw new JsonException("Use a timestamp with Z or an explicit ±HH:mm offset.");
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
            => writer.WriteStringValue(value);
    }
}
