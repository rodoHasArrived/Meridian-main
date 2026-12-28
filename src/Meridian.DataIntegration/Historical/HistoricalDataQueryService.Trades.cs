using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Storage.Replay;

namespace Meridian.DataIntegration.Historical;

public sealed partial class HistoricalDataQueryService
{
    // Corrections may land after the trade file has closed, even on the next UTC date.
    // Enumerate again on each read. A cached trade partition alone cannot prove its volume.
    private void IncludeAmendmentFiles(List<string> files, string fileSymbol, HistoricalDataQuery fileQuery)
    {
        var selected = files.ToHashSet(StringComparer.Ordinal);
        foreach (var file in FindDataFilesForSymbol(fileSymbol))
        {
            var relative = Path.GetRelativePath(_dataRoot, file);
            if (!IsAmendmentPartition(relative))
                continue;
            var date = ExtractDateFromPath(relative);
            if (date is { } day && (day < fileQuery.From || day > fileQuery.To))
                continue;
            if (selected.Add(file))
                files.Add(file);
        }
    }

    private static bool IsAmendmentPartition(string relative)
    {
        const string type = nameof(MarketEventType.TradeAmendment);
        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (parts.Contains(type, StringComparer.OrdinalIgnoreCase))
            return true;
        var file = parts[^1];
        return file.Split('_', '.').Contains(type, StringComparer.OrdinalIgnoreCase);
    }

    private async Task<IReadOnlyList<TradeMinute>> ReadEffectiveMinutesAsync(
        List<string> files, IReadOnlySet<string> adjacentPartitions, HistoricalBarsQuery query,
        long bucketTicks, Func<DateTimeOffset, bool> hasLegacyBucket, CancellationToken ct)
    {
        long? bucket = null;
        string? firstSource = null;
        string? firstFeed = null;
        var replay = JsonlReplayer.ForTradeProjection(_dataRoot, query.Symbol,
            files.Select(file => Path.GetRelativePath(_dataRoot, file)), query.From, query.To, adjacentPartitions,
            CheckCoverage);
        var scanner = new TradeMinuteScanner(query.Symbol);
        await foreach (var item in replay.ReadEventsAsync(ct).ConfigureAwait(false))
        {
            if (item.Payload is Trade trade)
                scanner.AddResolved(trade, item.Source);
        }
        return scanner.Minutes;

        // The replay visits in-window originals in execution order. Looking only at
        // surviving trades would let a legacy copy undo a cancellation.
        void CheckCoverage(string source, Trade trade)
        {
            var interval = trade.Timestamp.UtcTicks / bucketTicks;
            var feed = trade.Origin?.Feed;
            if (interval != bucket)
            {
                if (hasLegacyBucket(new DateTimeOffset(interval * bucketTicks, TimeSpan.Zero)))
                    throw new InvalidDataException("A chart interval mixes legacy and native trade partitions.");
                firstSource = source;
                firstFeed = feed;
                bucket = interval;
            }
            // A venue print can be in a second vendor's consolidated feed under a
            // different ID. Native IDs prove uniqueness only within their source and
            // feed. Preserve the existing mixed provenance rule for legacy-only bars.
            else if ((firstFeed is not null || feed is not null) &&
                (!string.Equals(firstSource, source, StringComparison.OrdinalIgnoreCase) ||
                 !string.Equals(firstFeed, feed, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Multiple feeds cover the same chart interval.");
        }
    }
}
