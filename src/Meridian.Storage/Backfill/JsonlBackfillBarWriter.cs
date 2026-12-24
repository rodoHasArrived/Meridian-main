using System.Text.Json;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.Archival;
using Meridian.Storage.Policies;

namespace Meridian.Storage.Backfill;

/// <summary>
/// Writes backfill batches through the shared JSONL naming policy and atomic append primitive.
/// Bars are stored as market events, the record replay and backtests read. Earlier versions stored
/// bare bars; <see cref="StoredMarketEventJson"/> still reads those files in place.
/// </summary>
public sealed class JsonlBackfillBarWriter(string dataRoot) : IBackfillBarWriter
{
    public async Task<string> WriteAsync(
        DataGranularity granularity,
        IReadOnlyList<HistoricalBar> bars,
        string fallbackSource,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bars);
        if (bars.Count == 0)
            throw new ArgumentException("A historical bar batch must not be empty.", nameof(bars));

        ct.ThrowIfCancellationRequested();
        var events = bars.Select(bar => MarketEvent.HistoricalBar(
            bar.ToTimestampUtc(), bar.Symbol, bar, ResolveSource(bar.Source), bar.SequenceNumber)).ToArray();
        var policy = new JsonlStoragePolicy(new StorageOptions
        {
            RootPath = dataRoot,
            NamingConvention = FileNamingConvention.BySymbol,
            DatePartition = DatePartition.Daily,
            FilePrefix = BackfillBarFiles.Prefix(granularity)
        });
        var path = policy.GetPath(events[0]);
        var lines = events.Select(evt => JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
        await AtomicFileWriter.AppendLinesAsync(path, lines, ct).ConfigureAwait(false);
        return path;

        string ResolveSource(string? source) =>
            string.IsNullOrWhiteSpace(source) || string.Equals(source, "composite", StringComparison.OrdinalIgnoreCase)
                ? fallbackSource
                : source;
    }
}
