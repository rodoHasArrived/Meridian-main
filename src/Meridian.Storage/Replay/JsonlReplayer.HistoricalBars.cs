using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Storage.Backfill;
using Meridian.Storage.Lifecycle;

namespace Meridian.Storage.Replay;

public sealed partial class JsonlReplayer
{
    private ResearchWorkingSetManifest? VerifiedManifest { get; init; }

    /// <summary>
    /// Verify a sealed scope and use only its pinned partitions and download evidence.
    /// An earlier knowledge cutoff also restricts which receipts can select adjusted bars.
    /// </summary>
    public static async Task<JsonlReplayer> ForEffectiveWorkingSetAsync(
        string dataRoot, string workingSetId, IReadOnlyList<string> symbols, DateOnly from, DateOnly to,
        DateTimeOffset? knownBy = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        if (from > to)
            throw new ArgumentException("Replay dates must be ordered.", nameof(to));
        var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var symbol in symbols)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
            order.TryAdd(symbol.Trim(), order.Count);
        }

        var decision = await FileResearchWorkingSetStore.CheckReplayAsync(
            dataRoot, workingSetId, order.Keys.ToArray(), from, to, ct: ct).ConfigureAwait(false);
        if (!decision.Permitted || decision.Manifest is not { } manifest)
            throw new InvalidDataException(decision.Reason);

        return new JsonlReplayer(dataRoot, order, from, to)
        {
            EffectiveObservations = true,
            KnownBy = knownBy > manifest.SealedAtUtc ? manifest.SealedAtUtc : knownBy,
            VerifiedPartitions = decision.VerifiedPartitions,
            VerifiedManifest = manifest
        };
    }

    private bool WithinReceiptScope(MarketEvent item, HistoricalReplay? history)
    {
        if (VerifiedManifest is { } seal && item.ReceivedAtUtc > seal.SealedAtUtc)
            return false;
        // An append during the replay must not outrun its download evidence.
        if (history is not null && item.ReceivedAtUtc > history.SeriesThrough &&
            HistoricalBarVersions.RequiresSeriesEvidence(item))
            return false;
        if (KnownBy is not { } cutoff)
            return true;
        // An undated adjusted baseline may veto a later partial repricing.
        // It can never supply the value at a knowledge cutoff.
        return item.ReceivedAtUtc == default
            ? EffectiveObservations && HistoricalBarVersions.RequiresSeriesEvidence(item)
            : item.ReceivedAtUtc <= cutoff;
    }

    private static MarketEvent AtDeclaredWindow(MarketEvent item, HistoricalBar bar, bool nonDailyFile)
    {
        if (bar.AggregateWindow is not { Session: not "daily" } window)
        {
            if (nonDailyFile)
                throw new InvalidDataException("A non-daily archive with no declared intraday window requires raw inspection.");
            return item;
        }

        // Some writers use the session date and others use the provider clock.
        // Merge by the same closed interval before grouping the sorted pages.
        if (window.StartUtc == default || window.Duration <= TimeSpan.Zero ||
            string.IsNullOrWhiteSpace(window.Session) || string.IsNullOrWhiteSpace(window.RequestedInterval) ||
            window.Duration > DateTimeOffset.MaxValue - window.StartUtc)
            throw new InvalidDataException("The historical bar has no valid intraday interval.");
        return item with { Timestamp = window.StartUtc.ToUniversalTime() + window.Duration };
    }

    private sealed partial class HistoricalReplay(JsonlReplayer owner)
    {
        private readonly HistoricalBarVersions.ReplayProjection _bars = new(owner._fromUtcDate, owner.KnownBy.HasValue);
        internal DateTimeOffset SeriesThrough { get; } =
            owner.KnownBy ?? owner.VerifiedManifest?.SealedAtUtc ?? DateTimeOffset.UtcNow;

        internal void ObserveBar(MarketEvent item) => _bars.Observe(item);

        internal async Task PrepareBarsAsync(SpoolPageReader pages, CancellationToken ct)
        {
            if (!_bars.NeedsDownloads)
                return;

            var downloads = OpenDownloads();
            _bars.Use(downloads);

            // Discover every partial repricing before releasing even the earliest day
            // it affected. Reuse the sorted copy without reopening the source files.
            var window = new List<MarketEvent>();
            await foreach (var item in ReadAdjustedAsync(pages, ct).ConfigureAwait(false))
            {
                if (window.Count != 0 && item.Timestamp != window[0].Timestamp)
                    await InspectAsync().ConfigureAwait(false);
                window.Add(item);
            }
            if (window.Count != 0)
                await InspectAsync().ConfigureAwait(false);
            pages.Rewind();

            async Task InspectAsync()
            {
                await downloads.LoadAsync(window, ct).ConfigureAwait(false);
                _bars.Current(window);
                window.Clear();
            }
        }

        private SeriesDownloads OpenDownloads()
        {
            if (owner.VerifiedManifest is { } manifest)
                return manifest.OpenSeriesDownloads(owner._path, SeriesThrough);
            if (owner.VerifiedPartitions is not null)
                throw new InvalidDataException("Adjusted prices need sealed download evidence. Use ForEffectiveWorkingSetAsync.");
            if (JsonlArchiveFiles.Exists(owner._path))
                throw new InvalidDataException("A standalone file has no adjusted-series evidence. Use the data root or inspect raw observations.");
            return new SeriesDownloads(owner._path, SeriesThrough);
        }

        internal IEnumerable<MarketEvent> SelectWindow(List<MarketEvent> window, CancellationToken ct)
        {
            var latest = AggregateRevision.Current(window.Where(AggregateRevision.IsStreaming))
                .ToHashSet<MarketEvent>(ReferenceEqualityComparer.Instance);
            if (window.Any(item => item.Payload is HistoricalTrade))
                Select(window, latest, ct);
            if (window.Any(item => item.Payload is HistoricalBar))
                latest.UnionWith(_bars.Current(window.Where(item => item.Payload is HistoricalBar).ToArray()));

            // Keep the original merge order, including unrelated records at the same time.
            return window.Where(item => (item.Payload is not (HistoricalTrade or HistoricalBar) &&
                !AggregateRevision.IsStreaming(item)) || latest.Remove(item));
        }
    }
}
