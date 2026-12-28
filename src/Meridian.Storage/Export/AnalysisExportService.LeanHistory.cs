using System.Text.Json;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;

namespace Meridian.Storage.Export;

public sealed partial class AnalysisExportService
{
    /// <summary>UTC ZIP boundaries and provider trade dates need not coincide.</summary>
    private sealed class LeanHistory(string symbol)
    {
        private readonly HistoricalTradeIndex _index = new();
        private bool? _typed;
        private readonly record struct Row(DateTimeOffset Time, byte Remainder, int Group, decimal Price, decimal Quantity);

        public static MarketEvent? ReadFlatTrade(JsonElement root)
        {
            // Old flat timestamp/price/size rows have no source identity. Never
            // route a serialized HistoricalTrade through that compatibility path.
            if (!root.EnumerateObject().Any(p => p.Name.ToLowerInvariant() is
                "tradeid" or "tradeidsource" or "origin" or "arrivalid" or "nanosecondremainder" or "providerupdate" or "feed"))
                return null;
            if (!root.TryGetProperty("source", out _) && !root.TryGetProperty("Source", out _))
                throw new InvalidDataException("A historical trade with identity fields must declare its provider.");
            var trade = root.Deserialize<HistoricalTrade>(MarketDataJsonContext.HighPerformanceOptions)
                ?? throw new InvalidDataException("Missing historical trade payload.");
            return new(trade.Timestamp, trade.Symbol, MarketEventType.HistoricalTrade, trade, trade.SequenceNumber, trade.Source);
        }

        public async Task<long> WriteAsync(SourceFile file, DateOnly day, StreamWriter writer, CancellationToken ct)
        {
            _index.AdvanceToUtcDate(day);
            var rows = new List<Row>();
            long count = 0;
            await foreach (var (at, price, quantity, item) in ReadLeanRowsAsync(file, historical: true, ct))
            {
                _typed ??= item is not null;
                if (_typed != (item is not null))
                    throw new InvalidDataException("Unattributed rows cannot be merged with historical trades.");
                if (item is null)
                {
                    if (price <= 0 || quantity <= 0)
                        throw new InvalidDataException("A trade must have positive price and quantity.");
                    var line = FormattableString.Invariant($"{at},{price:G29},{quantity:G29}");
                    await writer.WriteLineAsync(line.AsMemory(), ct);
                    count++;
                    continue;
                }

                if (item.Type != MarketEventType.HistoricalTrade || item.Payload is not HistoricalTrade trade ||
                    trade.Timestamp != item.Timestamp || DateOnly.FromDateTime(trade.Timestamp.UtcDateTime) != day ||
                    !string.Equals(symbol, item.EffectiveSymbol, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Unexpected observation in a historical trade partition.");
                if (_index.Add(item.Source, trade, out var group))
                    rows.Add(new(trade.Timestamp, trade.SourceNanosecondRemainder, group, trade.Price, trade.Quantity));
            }

            // A later file can invalidate the original print. Stage only a single
            // UTC day's measurements, preserving source order for exact ties.
            _index.Verify(ct);
            rows.Sort(static (left, right) => (left.Time, left.Remainder, left.Group)
                .CompareTo((right.Time, right.Remainder, right.Group)));
            foreach (var row in rows)
            {
                if (!_index.IsActive(row.Group))
                    continue;
                var stamp = row.Remainder == 0
                    ? FormattableString.Invariant($"{row.Time.UtcDateTime:O}")
                    : FormattableString.Invariant($"{row.Time.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss.fffffff}{row.Remainder:00}Z");
                var line = FormattableString.Invariant($"{stamp},{row.Price:G29},{row.Quantity:G29}");
                await writer.WriteLineAsync(line.AsMemory(), ct);
                count++;
            }
            return count;
        }
    }
}
