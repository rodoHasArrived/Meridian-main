using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Sdk;

namespace Meridian.Ui.Shared.Serialization;

// Only the ticket endpoints accept this wire representation. Keep the SDK and durable OMS journal
// serialization unchanged, including legacy numeric enums and decimal numbers.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true,
    AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    Converters = [
        typeof(TicketDecimalConverter), typeof(TicketEnumConverter<OrderType>),
        typeof(TicketEnumConverter<OrderSide>), typeof(TicketEnumConverter<TimeInForce>),
        typeof(TicketEnumConverter<OrderSessionIntent>), typeof(TicketEnumConverter<PositionIntent>)
    ])]
[JsonSerializable(typeof(OrderRequest))]
internal sealed partial class ExecutionTicketJsonContext : JsonSerializerContext;

/// <summary>Do not round an over-precise quantity or trigger during JSON binding.</summary>
internal sealed class TicketDecimalConverter : JsonConverter<decimal>
{
    public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var element = document.RootElement;
        if (element.ValueKind == JsonValueKind.String
            && !decimal.TryParse(element.GetString(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out _))
            throw new JsonException("An ungrouped decimal is required.");
        return SecurityScheduleDecimal.TryRead(element, out var value)
            ? value : throw new JsonException("The supplied decimal cannot be represented exactly.");
    }

    public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value);
}

/// <summary>Enum.TryParse alone also accepts combined names, for example "Limit, StopMarket" as StopLimit.</summary>
internal sealed class TicketEnumConverter<T> : JsonConverter<T> where T : struct, Enum
{
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number)
            && Enum.IsDefined(typeof(T), number))
            return (T)Enum.ToObject(typeof(T), number);
        if (reader.TokenType == JsonTokenType.String && reader.GetString() is { } text
            && Enum.TryParse<T>(text, ignoreCase: true, out var value)
            && Enum.IsDefined(value) && value.ToString().Equals(text, StringComparison.OrdinalIgnoreCase))
            return value;
        throw new JsonException("A single supported order term is required.");
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
