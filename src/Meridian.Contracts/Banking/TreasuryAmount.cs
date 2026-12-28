using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.Banking;

/// <summary>Reuses the exact decimal operations used for contractual schedules. Rounding is never implicit.</summary>
public static class TreasuryAmount
{
    public static decimal? SumExact(IEnumerable<decimal> amounts)
    {
        var items = amounts as decimal[] ?? amounts.ToArray();
        if (items.Length == 0 || SecurityScheduleDecimal.Sum(items, out var total) != SecurityScheduleDecimal.SumResult.Exact)
            return null;

        // The exact accumulator normalizes away trailing zeros. Restore the reported
        // decimal places where representable, without rounding intermediate totals.
        var scale = items.Max(item => item.Scale);
        var scaled = total + new decimal(0, 0, 0, false, scale);
        return scaled == total ? scaled : total;
    }

    internal static decimal Read(ref Utf8JsonReader reader)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var element = document.RootElement;
        if (element.ValueKind == JsonValueKind.String && !decimal.TryParse(element.GetString(),
            NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            throw new JsonException("Use a plain decimal amount without grouping or a currency sign.");
        if (!SecurityScheduleDecimal.TryRead(element, out var value))
            throw new JsonException("The amount must fit an exact decimal without rounding.");
        return value;
    }
}

/// <summary>Preserves numeric JSON for existing delivery formats while refusing implicit rounding.</summary>
public sealed class ExactTreasuryNumberConverter : JsonConverter<decimal>
{
    public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.Number && !options.NumberHandling.HasFlag(JsonNumberHandling.AllowReadingFromString))
            throw new JsonException("Supply a numeric amount.");
        return TreasuryAmount.Read(ref reader);
    }

    public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options)
        => writer.WriteNumberValue(value);
}

internal sealed class TreasuryDecimalConverter : JsonConverter<decimal>
{
    public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => TreasuryAmount.Read(ref reader);
    public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
}

internal sealed class OptionalTreasuryDecimalConverter : JsonConverter<decimal?>
{
    public override decimal? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => TreasuryAmount.Read(ref reader);
    public override void Write(Utf8JsonWriter writer, decimal? value, JsonSerializerOptions options)
        => writer.WriteStringValue(value?.ToString(CultureInfo.InvariantCulture));
}
