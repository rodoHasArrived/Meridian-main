using System.Text.Json;

namespace Meridian.Infrastructure.Adapters.Alpaca;

/// <summary>Decode the same RFC 3339 source clock on the wire and during historical retrieval.</summary>
internal static class AlpacaObservationTime
{
    public static bool TryRead(JsonElement observation, out DateTimeOffset timestamp, out byte remainder)
    {
        timestamp = default;
        remainder = 0;
        // JsonElement truncates at one tick. Rounding an eight- or nine-digit
        // fraction could advance the observation into the next trading date.
        if (!observation.TryGetProperty("t", out var value) || value.ValueKind != JsonValueKind.String ||
            !value.TryGetDateTimeOffset(out timestamp))
            return false;

        var text = value.GetString()!;
        if (text.Length < 20 || text[10] != 'T' ||
            !(text[^1] == 'Z' || text.Length >= 25 && text[^6] is '+' or '-' && text[^3] == ':'))
            return false;
        if (text[19] != '.')
            return true;
        var fraction = text.AsSpan(20, text.Length - 20 - (text[^1] == 'Z' ? 1 : 6));
        if (fraction.Length > 9)
            return false;
        if (fraction.Length >= 8)
            remainder = (byte)((fraction[7] - '0') * 10 + (fraction.Length == 9 ? fraction[8] - '0' : 0));
        return true;
    }
}
