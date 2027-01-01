using Meridian.Contracts.Backfill;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.Backfill;

namespace Meridian.Application.Backfill;

/// <summary>
/// Resolve the same acquisition windows for quota estimates, execution and interrupted jobs.
/// Older checkpoint versions can require coherent repricing but never authorize a skip.
/// </summary>
internal sealed class BackfillResumeCoverage
{
    private readonly BackfillRequest _request;
    private readonly IHistoricalDataProvider _route;
    private readonly BackfillStatusStore? _store;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<BackfillCoverageRange>>?[] _previous;

    public string Feed { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<BackfillCoverageRange>>? Current { get; }

    public BackfillResumeCoverage(
        BackfillRequest request, IHistoricalDataProvider route, BackfillStatusStore? store, bool strict = false)
    {
        _request = request;
        _route = route;
        _store = store;
        Feed = IntradayBackfillCoverage.CheckpointFeed(request.Granularity, route);

        IReadOnlyDictionary<string, IReadOnlyList<BackfillCoverageRange>>? Read(string feed) => strict
            ? store?.ReadSymbolCoverage(request.Granularity, route.Name, feed)
            : store?.TryReadSymbolCoverage(request.Granularity, route.Name, feed);

        Current = Read(Feed);
        var daily = request.Granularity == DataGranularity.Daily;
        _previous = daily && store is not null
            ? HistoricalAcquisitionEvidence.SupersededDailyCheckpointFeeds(route).Select(Read).ToArray()
            : [];
    }

    public sealed record SymbolPlan(
        IReadOnlyList<(DateOnly? From, DateOnly? To)> Ranges,
        DailyRefreshScope? Pending,
        IReadOnlyList<BackfillCoverageRange> Legacy,
        bool RecheckingLegacy,
        bool VerifyDailyPrices);

    public SymbolPlan ForSymbol(string symbol, CancellationToken ct = default)
    {
        var legacy = _previous.SelectMany(map => map?.GetValueOrDefault(symbol) ?? []).ToArray();
        var series = _request.Granularity == DataGranularity.Daily && (Feed != _route.CoverageFeed || legacy.Length > 0)
            ? HistoricalAcquisitionEvidence.DailySeries(_route, symbol, _request.From, _request.To).ToArray()
            : [];
        var tracksWindows = series.Any(candidate => candidate.TracksWindows);
        var pending = tracksWindows
            ? _store?.SeriesDownloads.PendingRefresh(symbol, _request.To, part =>
                series.Any(candidate => candidate.CanClose(part.Source, part.Feed, part.PriceBasis)), ct)
            : null;
        IReadOnlyList<(DateOnly? From, DateOnly? To)> entire = [(_request.From, _request.To)];
        var ranges = _request.ResumeFromCheckpoint && pending is null && Current?.GetValueOrDefault(symbol) is { Count: > 0 } covered
            ? BackfillCoverageMath.Missing(_request.From, _request.To, covered)
            : entire;

        var rechecking = legacy.Any(prior => ranges.Any(range =>
            (range.To is null || prior.From <= range.To) && (range.From is null || prior.To >= range.From)));

        // A newer checkpoint can split the outstanding dates. An adjusted replacement
        // requires a single coherent series, so a gap-only retry could never complete.
        if (rechecking && series.Any(candidate => candidate.Basis != HistoricalPriceBasis.Raw))
            ranges = entire;
        // An older label on a date-only route requires extra evidence only for
        // the symbol and dates it can affect, including adjusted prices.
        return new(ranges, pending, legacy, rechecking, tracksWindows || rechecking);
    }
}
