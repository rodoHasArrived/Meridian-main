using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using Meridian.Contracts.Domain;

namespace Meridian.DataIntegration.Historical;

/// <summary>
/// One minute of a stored file's trades. The ordinals are the positions of its first and last trade in
/// the file, so minutes fold into a longer bar with the open and close that reading the trades in file
/// order gives, even when prints were stored out of time order.
/// </summary>
internal sealed class TradeMinute(DateTimeOffset start)
{
    // Almost every minute has one source, so the common case allocates no collection.
    [JsonInclude] private string? _firstSource;
    [JsonInclude] private List<string>? _otherSources;

    [JsonInclude] public DateTimeOffset Start { get; } = start;
    [JsonInclude] public int FirstOrdinal { get; private set; } = -1;
    [JsonInclude] public int LastOrdinal { get; private set; }
    [JsonInclude] public decimal Open { get; private set; }
    [JsonInclude] public decimal High { get; private set; }
    [JsonInclude] public decimal Low { get; private set; }
    [JsonInclude] public decimal Close { get; private set; }
    [JsonInclude] public long Volume { get; private set; }
    [JsonInclude] public decimal PriceVolume { get; private set; }
    [JsonInclude] public int TradeCount { get; private set; }
    [JsonInclude] public bool HasUnattributedEvents { get; private set; }
    [JsonInclude] public bool? IsAdjusted { get; private set; }

    /// <summary>Distinct provenance labels in the order they were first read.</summary>
    [JsonIgnore]
    public IEnumerable<string> Sources =>
        _firstSource is null ? [] : _otherSources is null ? [_firstSource] : _otherSources.Prepend(_firstSource);

    internal void Write(BinaryWriter writer)
    {
        writer.Write(Start.UtcTicks);
        writer.Write(FirstOrdinal);
        writer.Write(LastOrdinal);
        writer.Write(Open);
        writer.Write(High);
        writer.Write(Low);
        writer.Write(Close);
        writer.Write(Volume);
        writer.Write(PriceVolume);
        writer.Write(TradeCount);
        writer.Write(HasUnattributedEvents);
        writer.Write(IsAdjusted.HasValue);
        if (IsAdjusted.HasValue)
            writer.Write(IsAdjusted.Value);
        writer.Write(_firstSource is not null);
        if (_firstSource is not null)
            writer.Write(_firstSource);
        writer.Write(_otherSources?.Count ?? 0);
        if (_otherSources is not null)
            foreach (var source in _otherSources)
                writer.Write(source);
    }

    internal static TradeMinute Read(BinaryReader reader)
    {
        var minute = new TradeMinute(new DateTimeOffset(reader.ReadInt64(), TimeSpan.Zero))
        {
            FirstOrdinal = reader.ReadInt32(),
            LastOrdinal = reader.ReadInt32(),
            Open = reader.ReadDecimal(),
            High = reader.ReadDecimal(),
            Low = reader.ReadDecimal(),
            Close = reader.ReadDecimal(),
            Volume = reader.ReadInt64(),
            PriceVolume = reader.ReadDecimal(),
            TradeCount = reader.ReadInt32(),
            HasUnattributedEvents = reader.ReadBoolean(),
            IsAdjusted = reader.ReadBoolean() ? reader.ReadBoolean() : null,
            _firstSource = reader.ReadBoolean() ? reader.ReadString() : null
        };
        var count = reader.ReadInt32();
        for (var i = 0; i < count; i++)
            (minute._otherSources ??= []).Add(reader.ReadString());
        return minute;
    }

    public void Add(int ordinal, decimal price, long size, string? source, bool? isAdjusted)
    {
        if (FirstOrdinal < 0)
        {
            FirstOrdinal = ordinal;
            Open = High = Low = price;
            IsAdjusted = isAdjusted;
        }
        else
        {
            High = Math.Max(High, price);
            Low = Math.Min(Low, price);
            // A regime survives only while every trade declares the same one.
            if (IsAdjusted != isAdjusted)
                IsAdjusted = null;
        }

        LastOrdinal = ordinal;
        Close = price;
        TradeCount++;
        if (size > 0)
        {
            Volume += size;
            PriceVolume += price * size;
        }

        if (source is null)
            HasUnattributedEvents = true;
        else if (_firstSource is null)
            _firstSource = source;
        else if (!string.Equals(_firstSource, source, StringComparison.OrdinalIgnoreCase) &&
                 _otherSources?.Contains(source, StringComparer.OrdinalIgnoreCase) != true)
            (_otherSources ??= []).Add(source);
    }
}

/// <summary>
/// Reads the trades of one symbol from a stored JSONL stream into minutes, parsing the UTF-8 bytes in
/// place. A line that is not a well-formed trade for the symbol is skipped.
/// </summary>
internal sealed class TradeMinuteScanner
{
    private const int InitialBufferSize = 256 * 1024;

    private readonly string _symbol;
    private readonly byte[] _symbolUtf8;
    private readonly Dictionary<long, TradeMinute> _minutes = [];
    private IReadOnlyList<TradeMinute>? _minutesInOrder;
    private TradeMinute? _current;
    private string? _lastSource;
    private byte[] _lastSourceUtf8 = [];
    private int _ordinal;

    public TradeMinuteScanner(string symbol)
    {
        _symbol = symbol;
        _symbolUtf8 = Encoding.UTF8.GetBytes(symbol);
    }

    /// <summary>Minutes that hold at least one trade, in the order of their first trade.</summary>
    public IReadOnlyList<TradeMinute> Minutes => _minutesInOrder ??= _minutes.Values.OrderBy(static minute => minute.FirstOrdinal).ToArray();

    /// <summary>Reads the stream to its end. Call once.</summary>
    public async Task ScanAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[InitialBufferSize];
        var filled = 0;
        var started = false;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false);
            if (read == 0)
                break;
            filled += read;

            var consumed = 0;
            if (!started)
            {
                if (filled < 3)
                    continue;
                started = true;
                if (buffer.AsSpan(0, 3).SequenceEqual(Encoding.UTF8.Preamble))
                    consumed = 3;
            }

            consumed += ReadLines(buffer.AsSpan(consumed, filled - consumed));
            buffer.AsSpan(consumed, filled - consumed).CopyTo(buffer);
            filled -= consumed;
            if (filled == buffer.Length)
                Array.Resize(ref buffer, buffer.Length * 2);
        }

        // The last line may have no newline while the live sink is still writing the file.
        ReadLine(buffer.AsSpan(0, filled));
    }

    private int ReadLines(ReadOnlySpan<byte> bytes)
    {
        var consumed = 0;
        int length;
        while ((length = bytes[consumed..].IndexOf((byte)'\n')) >= 0)
        {
            ReadLine(bytes.Slice(consumed, length));
            consumed += length + 1;
        }

        return consumed;
    }

    private void ReadLine(ReadOnlySpan<byte> line)
    {
        if (line.Length > 0 && line[^1] == (byte)'\r')
            line = line[..^1];
        if (line.IsEmpty)
            return;

        // Damaged UTF-8 is replaced, not refused, as a text reader does. Only such lines are re-encoded.
        if (!Utf8.IsValid(line))
            line = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(line));

        try
        {
            if (TryReadTrade(line, out var timestamp, out var price, out var size, out var source, out var isAdjusted))
                Add(timestamp, price, size, source, isAdjusted);
        }
        catch (JsonException)
        {
            // Skip malformed lines
        }
    }

    private void Add(DateTimeOffset timestamp, decimal price, long size, string? source, bool? isAdjusted)
    {
        var ticks = timestamp.UtcTicks - timestamp.UtcTicks % TimeSpan.TicksPerMinute;
        if (_current is not { } minute || minute.Start.UtcTicks != ticks)
        {
            if (!_minutes.TryGetValue(ticks, out minute!))
                _minutes[ticks] = minute = new TradeMinute(new DateTimeOffset(ticks, TimeSpan.Zero));
            _current = minute;
        }

        minute.Add(_ordinal++, price, size, source, isAdjusted);
    }

    // The whole line is read before anything is decided: a line with a syntax error anywhere is not a
    // record, and when a property is repeated the last one counts.
    private bool TryReadTrade(
        ReadOnlySpan<byte> line, out DateTimeOffset timestamp, out decimal price, out long size, out string? source, out bool? isAdjusted)
    {
        timestamp = default;
        price = 0m;
        size = 0L;
        source = null;
        isAdjusted = null;

        var reader = new Utf8JsonReader(line);
        reader.Read();
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            reader.Read();
            return false;
        }

        bool? typeIsTrade = null;
        var symbolMatches = false;
        DateTimeOffset? eventTime = null;
        var payload = default(PayloadFields);
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("type"u8))
            {
                reader.Read();
                typeIsTrade = reader.TokenType switch
                {
                    JsonTokenType.Number => reader.TryGetInt32(out var number) && number == 3,
                    JsonTokenType.String => IsText(ref reader, "Trade"),
                    _ => false
                };
                reader.Skip();
            }
            else if (reader.ValueTextEquals("symbol"u8))
            {
                reader.Read();
                symbolMatches = reader.TokenType == JsonTokenType.String &&
                    (reader.ValueTextEquals(_symbolUtf8) || IsText(ref reader, _symbol));
                reader.Skip();
            }
            else if (reader.ValueTextEquals("timestamp"u8))
            {
                reader.Read();
                eventTime = ReadTimestamp(ref reader);
            }
            else if (reader.ValueTextEquals("source"u8))
            {
                reader.Read();
                source = reader.TokenType == JsonTokenType.String ? ReadSource(ref reader) : null;
                reader.Skip();
            }
            else if (reader.ValueTextEquals("payload"u8))
            {
                reader.Read();
                payload = default;
                if (reader.TokenType == JsonTokenType.StartObject)
                    ReadPayload(ref reader, ref payload);
                else
                    reader.Skip();
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        // Reading past the end refuses trailing content.
        reader.Read();

        if ((typeIsTrade != true && !payload.KindIsTrade) || !symbolMatches ||
            payload.Price is not > 0m || payload.Size is not >= 0L ||
            (payload.Timestamp ?? eventTime) is not { } time)
            return false;

        timestamp = time;
        price = payload.Price.Value;
        size = payload.Size.Value;
        isAdjusted = payload.IsAdjusted;
        return true;
    }

    private struct PayloadFields
    {
        public bool KindIsTrade;
        public decimal? Price;
        public long? Size;
        public DateTimeOffset? Timestamp;
        public bool? IsAdjusted;
    }

    private static void ReadPayload(ref Utf8JsonReader reader, ref PayloadFields payload)
    {
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("price"u8))
            {
                reader.Read();
                payload.Price = reader.TokenType switch
                {
                    JsonTokenType.Number when reader.TryGetDecimal(out var number) => number,
                    JsonTokenType.String when decimal.TryParse(
                        reader.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var text) => text,
                    _ => null
                };
                reader.Skip();
            }
            else if (reader.ValueTextEquals("size"u8))
            {
                reader.Read();
                payload.Size = reader.TokenType switch
                {
                    JsonTokenType.Number when reader.TryGetInt64(out var number) => number,
                    JsonTokenType.String when long.TryParse(
                        reader.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var text) => text,
                    _ => null
                };
                reader.Skip();
            }
            else if (reader.ValueTextEquals("timestamp"u8))
            {
                reader.Read();
                payload.Timestamp = ReadTimestamp(ref reader);
            }
            else if (reader.ValueTextEquals("kind"u8))
            {
                reader.Read();
                payload.KindIsTrade = reader.TokenType == JsonTokenType.String && IsText(ref reader, "trade");
                reader.Skip();
            }
            else if (reader.ValueTextEquals("isAdjusted"u8))
            {
                reader.Read();
                payload.IsAdjusted = reader.TokenType switch
                {
                    JsonTokenType.True => true,
                    JsonTokenType.False => false,
                    _ => null
                };
                reader.Skip();
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }
    }

    private static bool IsText(ref Utf8JsonReader reader, string expected) =>
        reader.ValueTextEquals(expected) || string.Equals(reader.GetString(), expected, StringComparison.OrdinalIgnoreCase);

    private static DateTimeOffset? ReadTimestamp(ref Utf8JsonReader reader)
    {
        DateTimeOffset? result = null;
        if (reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out var text))
        {
            result = text;
        }
        else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var unix))
        {
            // Heuristic: > ~1e12 looks like ms, otherwise treat as seconds. A number outside the calendar,
            // such as microseconds, is no timestamp; it must not stop the rest of the file from being read.
            var milliseconds = unix > 1_000_000_000_000L;
            var limit = milliseconds ? DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() : DateTimeOffset.MaxValue.ToUnixTimeSeconds();
            var floor = DateTimeOffset.MinValue.ToUnixTimeSeconds();
            if (unix >= floor && unix <= limit)
                result = milliseconds ? DateTimeOffset.FromUnixTimeMilliseconds(unix) : DateTimeOffset.FromUnixTimeSeconds(unix);
        }

        reader.Skip();
        return result;
    }

    // Missing, blank and "unknown" labels all mean that the provenance is unknown. Consecutive trades
    // nearly always share a source, so its string is reused.
    private string? ReadSource(ref Utf8JsonReader reader)
    {
        if (_lastSourceUtf8.Length > 0 && reader.ValueTextEquals(_lastSourceUtf8))
            return _lastSource;

        var text = reader.GetString();
        _lastSourceUtf8 = Encoding.UTF8.GetBytes(text!);
        _lastSource = string.IsNullOrWhiteSpace(text) ||
                      string.Equals(text, MarketDataSources.Unknown, StringComparison.OrdinalIgnoreCase)
            ? null
            : text;
        return _lastSource;
    }
}
