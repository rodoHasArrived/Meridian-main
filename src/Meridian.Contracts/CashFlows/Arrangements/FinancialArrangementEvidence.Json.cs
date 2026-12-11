using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.CashFlows.Arrangements;

public static partial class FinancialArrangementEvidence
{
    /// <summary>
    /// Admits an export request before ordinary DTO binding can turn omitted contractual values into
    /// zero or discard unrecognized economics. Explicit numeric and decimal-string inputs are allowed.
    /// </summary>
    public static FinancialArrangementPreviewRequest ReadRequest(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(request.GetRawText()) > MaxPackageBytes)
            throw new JsonException("A bounded arrangement request object is required.");
        ValidateJsonShape(request);
        return request.Deserialize(FinancialArrangementEvidenceRequestJsonContext.Default.FinancialArrangementPreviewRequest)
            ?? throw new JsonException("An arrangement definition is required.");
    }

    private static void ValidateJsonShape(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new JsonException("Duplicate evidence property.");
                ValidateJsonShape(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Null)
                    throw new JsonException("Evidence arrays cannot contain empty rows.");
                ValidateJsonShape(item);
            }
        }
    }
}

/// <summary>Rejects contractual values that decimal parsing would otherwise round during authoring.</summary>
internal sealed class FinancialArrangementRequestDecimalConverter : JsonConverter<decimal>
{
    public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var element = document.RootElement;
        if (element.ValueKind == JsonValueKind.String
            && !decimal.TryParse(element.GetString(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out _))
            throw new JsonException("Arrangement financial values must use ungrouped invariant decimal strings.");
        if (SecurityScheduleDecimal.TryRead(element, out var value))
            return value;
        throw new JsonException("Arrangement financial values must be exactly representable invariant decimals.");
    }

    public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options)
        => writer.WriteNumberValue(value);
}

/// <summary>Only decimal values are strings; dates, integral versions and identities keep their usual JSON shape.</summary>
internal sealed class FinancialArrangementEvidenceDecimalConverter : JsonConverter<decimal>
{
    public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String
            && decimal.TryParse(reader.GetString(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var value))
            return value;
        throw new JsonException("Evidence financial values must be exact invariant decimal strings.");
    }

    public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    Converters = [typeof(FinancialArrangementEvidenceDecimalConverter)])]
[JsonSerializable(typeof(FinancialArrangementEvidencePacket))]
[JsonSerializable(typeof(FinancialArrangementEvidenceContent))]
[JsonSerializable(typeof(FinancialArrangementEvidenceReplay))]
[JsonSerializable(typeof(FinancialArrangementPreview))]
internal sealed partial class FinancialArrangementEvidenceJsonContext : JsonSerializerContext;

/// <summary>Authoring admission accepts explicit decimals while preserving required economic fields.</summary>
[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    UseStringEnumConverter = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    Converters = [typeof(FinancialArrangementRequestDecimalConverter)])]
[JsonSerializable(typeof(FinancialArrangementPreviewRequest))]
internal sealed partial class FinancialArrangementEvidenceRequestJsonContext : JsonSerializerContext;
