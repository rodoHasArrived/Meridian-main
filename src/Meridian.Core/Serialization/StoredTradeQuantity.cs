using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Meridian.Core.Serialization;

/// <summary>Reads one optional exact size without rounding or accepting duplicate fields.</summary>
public struct StoredTradeQuantity
{
    private bool _seen;
    public decimal? Value { get; private set; }
    public bool Invalid { get; private set; }

    /// <summary>Matches the case-insensitive property binding used by the stored event reader.</summary>
    public static bool IsField(ref Utf8JsonReader reader) => reader.ValueIsEscaped
        ? string.Equals(reader.GetString(), "exactSize", StringComparison.OrdinalIgnoreCase)
        : Ascii.EqualsIgnoreCase(reader.ValueSpan, "exactSize"u8);

    /// <summary>The reader is positioned at the value of the exact size field.</summary>
    public void Read(ref Utf8JsonReader reader)
    {
        Invalid |= _seen;
        _seen = true;
        if (reader.TokenType == JsonTokenType.Null)
            return;
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetDecimal(out var size) || size <= 0)
        {
            Invalid = true;
            return;
        }
        // Decimal parsing can silently round a long mantissa or a tiny exponent.
        if (reader.ValueSpan.Length > 28 || reader.ValueSpan.IndexOfAny((byte)'e', (byte)'E') >= 0)
        {
            using var raw = JsonDocument.ParseValue(ref reader);
            using var projected = JsonDocument.Parse(size.ToString("G29", CultureInfo.InvariantCulture));
            Invalid |= !JsonElement.DeepEquals(raw.RootElement, projected.RootElement);
        }
        Value = size;
    }
}
