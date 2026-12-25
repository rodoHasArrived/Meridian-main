using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;

namespace Meridian.DataIntegration.Historical;

/// <summary>The parts of a stored trade that a bar is built from.</summary>
internal readonly record struct HistoricalTradePrint(
    DateTimeOffset Timestamp, decimal Price, long Size, string? Source, bool? IsAdjusted);

/// <summary>
/// Reads one symbol's trades from stored JSON lines. <see cref="TryRead"/> takes the common form from the
/// UTF-8 bytes in one pass. A line in any other form goes to <see cref="TryReadDocument"/>, which defines
/// what is accepted, so both give the same answer for every line. Not safe for concurrent use.
/// </summary>
internal sealed class HistoricalTradeLineReader(string symbol)
{
    private readonly bool _asciiSymbol = Ascii.IsValid(symbol);
    private readonly List<(byte[] Text, string? Source)> _sources = [];

    /// <exception cref="InvalidOperationException">The line is JSON but not an object, or holds an unreadable text value.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A numeric timestamp is out of range.</exception>
    public bool TryRead(ReadOnlySpan<byte> line, out HistoricalTradePrint trade) =>
        TryReadCommonForm(line, out trade) ?? TryReadDocument(Encoding.UTF8.GetString(line), symbol, out trade);

    /// <returns><see langword="null"/> when the line needs <see cref="TryReadDocument"/>.</returns>
    private bool? TryReadCommonForm(ReadOnlySpan<byte> line, out HistoricalTradePrint trade)
    {
        trade = default;
        if (!_asciiSymbol)
            return null;

        try
        {
            var reader = new Utf8JsonReader(line);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return null;

            var seen = Fields.None;
            bool isTrade = false, isSymbol = false, hasTime = false;
            var payload = default(Payload);
            var time = default(DateTimeOffset);
            string? source = null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueIsEscaped)
                    return null;
                var field = reader.ValueTextEquals("type"u8) ? Fields.Type
                    : reader.ValueTextEquals("symbol"u8) ? Fields.Symbol
                    : reader.ValueTextEquals("source"u8) ? Fields.Source
                    : reader.ValueTextEquals("timestamp"u8) ? Fields.Timestamp
                    : reader.ValueTextEquals("payload"u8) ? Fields.Payload
                    : Fields.None;
                // The last of two equal names counts. That is rare, so the document reader decides it.
                if ((seen & field) != 0)
                    return null;
                seen |= field;
                reader.Read();
                switch (field)
                {
                    case Fields.Type when reader.TokenType == JsonTokenType.Number:
                        isTrade = reader.TryGetInt32(out var number) && number == 3;
                        break;
                    case Fields.Type:
                        if (TextEquals(ref reader, "Trade") is not { } named)
                            return null;
                        isTrade = named;
                        break;
                    case Fields.Symbol:
                        if (TextEquals(ref reader, symbol) is not { } same)
                            return null;
                        isSymbol = same;
                        break;
                    case Fields.Source when reader.TokenType == JsonTokenType.String:
                        if (reader.ValueIsEscaped)
                            return null;
                        source = ReadSource(reader.ValueSpan);
                        break;
                    case Fields.Timestamp:
                        if (TryReadTime(ref reader, out time) is not { } read)
                            return null;
                        hasTime = read;
                        break;
                    case Fields.Payload when reader.TokenType == JsonTokenType.StartObject:
                        if (!TryReadPayload(ref reader, out payload))
                            return null;
                        break;
                }

                reader.Skip();
            }

            // Reports anything after the object, as the document reader does.
            reader.Read();
            if (!(isTrade || payload.IsTrade) || !isSymbol || payload.Price <= 0m || payload.Size is not >= 0 ||
                !(payload.HasTime || hasTime))
                return false;
            trade = new HistoricalTradePrint(payload.HasTime ? payload.Time : time, payload.Price, payload.Size.Value, source, payload.IsAdjusted);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <returns><see langword="false"/> when the line needs <see cref="TryReadDocument"/>.</returns>
    private static bool TryReadPayload(ref Utf8JsonReader reader, out Payload payload)
    {
        payload = default;
        var seen = Fields.None;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueIsEscaped)
                return false;
            var field = reader.ValueTextEquals("price"u8) ? Fields.Price
                : reader.ValueTextEquals("size"u8) ? Fields.Size
                : reader.ValueTextEquals("timestamp"u8) ? Fields.Timestamp
                : reader.ValueTextEquals("kind"u8) ? Fields.Type
                : reader.ValueTextEquals("isAdjusted"u8) ? Fields.IsAdjusted
                : Fields.None;
            if ((seen & field) != 0)
                return false;
            seen |= field;
            reader.Read();
            switch (field)
            {
                case Fields.Price or Fields.Size when reader.TokenType == JsonTokenType.String:
                    return false;
                case Fields.Price when reader.TokenType == JsonTokenType.Number:
                    payload.Price = reader.TryGetDecimal(out var price) ? price : 0m;
                    break;
                case Fields.Size when reader.TokenType == JsonTokenType.Number:
                    payload.Size = reader.TryGetInt64(out var size) ? size : null;
                    break;
                case Fields.Timestamp:
                    if (TryReadTime(ref reader, out payload.Time) is not { } read)
                        return false;
                    payload.HasTime = read;
                    break;
                case Fields.Type:
                    if (TextEquals(ref reader, "trade") is not { } named)
                        return false;
                    payload.IsTrade = named;
                    break;
                case Fields.IsAdjusted:
                    payload.IsAdjusted = reader.TokenType switch
                    {
                        JsonTokenType.True => true,
                        JsonTokenType.False => false,
                        _ => null
                    };
                    break;
            }

            reader.Skip();
        }

        return true;
    }

    /// <summary>Compares a text value ignoring case. Null when it is not plain ASCII.</summary>
    private static bool? TextEquals(ref Utf8JsonReader reader, ReadOnlySpan<char> expected) =>
        reader.TokenType != JsonTokenType.String ? false
        : reader.ValueIsEscaped || !Ascii.IsValid(reader.ValueSpan) ? null
        : Ascii.EqualsIgnoreCase(reader.ValueSpan, expected);

    /// <summary>Reads an ISO 8601 text value. Null when the value is a number or holds an escape.</summary>
    private static bool? TryReadTime(ref Utf8JsonReader reader, out DateTimeOffset value)
    {
        value = default;
        return reader.TokenType switch
        {
            JsonTokenType.Number => null,
            JsonTokenType.String => reader.ValueIsEscaped ? null : reader.TryGetDateTimeOffset(out value),
            _ => false
        };
    }

    /// <summary>A file names few sources, so each label is decoded once and its text is shared.</summary>
    private string? ReadSource(ReadOnlySpan<byte> text)
    {
        foreach (var known in _sources)
        {
            if (text.SequenceEqual(known.Text))
                return known.Source;
        }

        var source = NormalizeSource(Encoding.UTF8.GetString(text));
        if (_sources.Count < 64)
            _sources.Add((text.ToArray(), source));
        return source;
    }

    [Flags]
    private enum Fields
    {
        None = 0,
        Type = 1,
        Symbol = 2,
        Source = 4,
        Timestamp = 8,
        Payload = 16,
        Price = 32,
        Size = 64,
        IsAdjusted = 128
    }

    private struct Payload
    {
        public decimal Price;
        public long? Size;
        public DateTimeOffset Time;
        public bool HasTime;
        public bool IsTrade;
        public bool? IsAdjusted;
    }

    /// <summary>The rules for every form of line.</summary>
    internal static bool TryReadDocument(string line, string symbol, out HistoricalTradePrint trade)
    {
        trade = default;

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (!IsTradeEvent(root))
            {
                return false;
            }

            if (!root.TryGetProperty("symbol", out var symbolEl) || symbolEl.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var lineSymbol = symbolEl.GetString();
            if (lineSymbol is null || !string.Equals(lineSymbol, symbol, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!payload.TryGetProperty("price", out var priceEl) || !TryReadDecimal(priceEl, out var price) || price <= 0m)
            {
                return false;
            }

            if (!payload.TryGetProperty("size", out var sizeEl) || !TryReadInt64(sizeEl, out var size) || size < 0)
            {
                return false;
            }

            var source = ReadEventSource(root);
            var isAdjusted = ReadAdjustmentRegime(payload);

            // Prefer payload timestamp (event time) if present; fall back to top-level timestamp.
            if (!(payload.TryGetProperty("timestamp", out var payloadTs) && TryReadTimestamp(payloadTs, out var timestamp)) &&
                !(root.TryGetProperty("timestamp", out var topTs) && TryReadTimestamp(topTs, out timestamp)))
            {
                return false;
            }

            trade = new HistoricalTradePrint(timestamp, price, size, source, isAdjusted);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsTradeEvent(JsonElement root)
    {
        if (root.TryGetProperty("type", out var typeEl))
        {
            switch (typeEl.ValueKind)
            {
                case JsonValueKind.Number:
                    if (typeEl.TryGetInt32(out var typeNum) && typeNum == 3)
                        return true;
                    break;
                case JsonValueKind.String:
                    if (string.Equals(typeEl.GetString(), "Trade", StringComparison.OrdinalIgnoreCase))
                        return true;
                    break;
            }
        }

        if (root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object)
        {
            if (payload.TryGetProperty("kind", out var kindEl) && kindEl.ValueKind == JsonValueKind.String)
            {
                return string.Equals(kindEl.GetString(), "trade", StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    /// <summary>
    /// Reads the stored provenance label from the event envelope's top-level <c>source</c>
    /// property. Missing, blank, and the at-rest <see cref="MarketDataSources.Unknown"/>
    /// sentinel all collapse to <see langword="null"/>: the read model has exactly one
    /// representation of "provenance unknown".
    /// </summary>
    private static string? ReadEventSource(JsonElement root)
    {
        if (!root.TryGetProperty("source", out var sourceEl) || sourceEl.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return NormalizeSource(sourceEl.GetString());
    }

    private static string? NormalizeSource(string? source) =>
        string.IsNullOrWhiteSpace(source) || string.Equals(source, MarketDataSources.Unknown, StringComparison.OrdinalIgnoreCase)
            ? null
            : source;

    /// <summary>
    /// Reads the price-adjustment regime declared by the stored payload's <c>isAdjusted</c>
    /// property when one is present (<see cref="HistoricalBar.IsAdjusted"/> semantics: true =
    /// split/dividend adjusted, false = raw exchange prices). Payloads that do not declare a
    /// regime — including every plain trade print today — propagate the honest
    /// <see langword="null"/> (unknown).
    /// </summary>
    private static bool? ReadAdjustmentRegime(JsonElement payload)
    {
        if (!payload.TryGetProperty("isAdjusted", out var adjustedEl))
        {
            return null;
        }

        return adjustedEl.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static bool TryReadDecimal(JsonElement element, out decimal value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetDecimal(out value);
            case JsonValueKind.String:
                return decimal.TryParse(element.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
            default:
                value = 0m;
                return false;
        }
    }

    private static bool TryReadInt64(JsonElement element, out long value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetInt64(out value);
            case JsonValueKind.String:
                return long.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            default:
                value = 0L;
                return false;
        }
    }

    internal static bool TryReadTimestamp(JsonElement element, out DateTimeOffset value)
    {
        if (element.ValueKind == JsonValueKind.String && element.TryGetDateTimeOffset(out value))
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var unixMs))
        {
            // Heuristic: > ~1e12 looks like ms, otherwise treat as seconds.
            value = unixMs > 1_000_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(unixMs)
                : DateTimeOffset.FromUnixTimeSeconds(unixMs);
            return true;
        }

        value = default;
        return false;
    }
}
