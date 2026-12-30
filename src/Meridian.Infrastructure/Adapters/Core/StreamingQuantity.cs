using System.Globalization;
using System.Text.Json;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>Preserve exact JSON quantities alongside the legacy whole-unit projection.</summary>
internal static class StreamingQuantity
{
    public static decimal Read(JsonElement value, bool positive = false)
    {
        var amount = value.GetDecimal();
        if (amount < 0 || amount > long.MaxValue || positive && amount == 0)
            throw new JsonException();
        // Decimal parsing can round quantities below its supported scale. Reject those
        // rather than certifying an inferred zero or a rounded value as venue evidence.
        var text = value.GetRawText();
        if (text.Length > 28 || text.Contains('e', StringComparison.OrdinalIgnoreCase))
        {
            using var projected = JsonDocument.Parse(amount.ToString("G29", CultureInfo.InvariantCulture));
            if (!JsonElement.DeepEquals(value, projected.RootElement))
                throw new JsonException();
        }
        return amount;
    }
}
