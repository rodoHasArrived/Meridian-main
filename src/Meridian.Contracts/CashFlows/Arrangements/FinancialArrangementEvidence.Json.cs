using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Meridian.Contracts.Calendars;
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

    /// <summary>
    /// Admits an export request that may also carry an optional <c>scenarios</c> selection. The selection is
    /// read with the same strict decimal and required-member rules; the remaining object must be an ordinary
    /// preview request, so a scenario can never introduce different terms, dates or curves.
    /// </summary>
    public static (FinancialArrangementPreviewRequest Request, FinancialArrangementEvidenceScenarioSelection? Scenarios) ReadExportRequest(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(request.GetRawText()) > MaxPackageBytes)
            throw new JsonException("A bounded arrangement request object is required.");
        ValidateJsonShape(request);
        JsonElement? scenarios = null;
        var remainder = new JsonObject();
        foreach (var property in request.EnumerateObject())
        {
            if (string.Equals(property.Name, "scenarios", StringComparison.OrdinalIgnoreCase))
                scenarios = property.Value;
            else
                remainder[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        }
        var preview = ReadRequest(JsonSerializer.SerializeToElement(remainder));
        if (scenarios is not { ValueKind: not JsonValueKind.Null } selection)
            return (preview, null);
        if (selection.ValueKind != JsonValueKind.Object)
            throw new JsonException("The scenario selection must be an object.");
        var read = selection.Deserialize(FinancialArrangementEvidenceRequestJsonContext.Default.FinancialArrangementEvidenceScenarioSelection)
            ?? throw new JsonException("The scenario selection must be an object.");
        if (read.Calls is null && read.Prepayment is null)
            throw new JsonException("Select a call or prepayment scenario to retain, or omit the scenario selection.");
        return (preview, read);
    }

    public static IBusinessDayCalendarSource RetainedCalendars(FinancialArrangementPreview preview)
        => ContractualCashFlowEngine.ReplayCalendars(preview.EngineResult!.Evidence.Calendars);

    public static JsonElement ValuationJson(ArrangementValuation value)
        => JsonSerializer.SerializeToElement(value, FinancialArrangementEvidenceJsonContext.Default.ArrangementValuation);

    public static JsonElement ValuationRequestJson(ArrangementValuationRequest request)
        => JsonSerializer.SerializeToElement(request, FinancialArrangementEvidenceJsonContext.Default.ArrangementValuationRequest);

    public static ArrangementCoverageRequest ReadCoverageRequest(JsonElement request)
        => ReadAnalysis(request, FinancialArrangementEvidenceRequestJsonContext.Default.ArrangementCoverageRequest);

    public static ArrangementValuationRequest ReadValuationRequest(JsonElement request)
        => ReadAnalysis(request, FinancialArrangementEvidenceRequestJsonContext.Default.ArrangementValuationRequest);

    public static ArrangementInterimRequest ReadInterimRequest(JsonElement request)
        => ReadAnalysis(request, FinancialArrangementEvidenceRequestJsonContext.Default.ArrangementInterimRequest);

    public static ArrangementStudyRequest ReadStudyRequest(JsonElement request)
        => ReadAnalysis(request, FinancialArrangementEvidenceRequestJsonContext.Default.ArrangementStudyRequest);

    private static T ReadAnalysis<T>(JsonElement request, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class
    {
        if (request.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(request.GetRawText()) > MaxPackageBytes)
            throw new JsonException("A bounded arrangement request object is required.");
        ValidateJsonShape(request);
        return request.Deserialize(type) ?? throw new JsonException("Complete arrangement terms are required.");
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
[JsonSerializable(typeof(ArrangementValuation))]
[JsonSerializable(typeof(ArrangementValuationRequest))]
[JsonSerializable(typeof(ArrangementStudyPacket))]
[JsonSerializable(typeof(ArrangementStudyContent))]
[JsonSerializable(typeof(FinancialArrangementEvidencePacket))]
[JsonSerializable(typeof(FinancialArrangementEvidenceContent))]
[JsonSerializable(typeof(FinancialArrangementEvidenceReplay))]
[JsonSerializable(typeof(FinancialArrangementPreview))]
[JsonSerializable(typeof(FinancialArrangementEvidenceScenarios))]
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
[JsonSerializable(typeof(FinancialArrangementEvidenceScenarioSelection))]
[JsonSerializable(typeof(ArrangementCoverageRequest))]
[JsonSerializable(typeof(ArrangementValuationRequest))]
[JsonSerializable(typeof(ArrangementInterimRequest))]
[JsonSerializable(typeof(ArrangementStudyRequest))]
internal sealed partial class FinancialArrangementEvidenceRequestJsonContext : JsonSerializerContext;
