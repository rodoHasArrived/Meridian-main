using Meridian.Contracts.Backfill;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Application.Backfill;

internal static class IntradayBackfillCoverage
{
    // Date-only intraday checkpoints predate interval proofs and cannot satisfy resume.
    public static string CheckpointFeed(DataGranularity granularity, IHistoricalDataProvider provider)
        => granularity.IsIntraday() ? $"verified-intraday-v1:{provider.CoverageFeed}"
            : granularity == DataGranularity.Daily ? HistoricalAcquisitionEvidence.DailyCheckpointFeed(provider)
            : provider.CoverageFeed;

    public static BackfillIntradayCoverage Assess(
        DataGranularity granularity,
        IHistoricalAggregateBarProvider? provider,
        HistoricalSessionSchedule? schedule,
        IReadOnlyList<DateOnly>? expected,
        IReadOnlyList<(MarketEvent Event, DateOnly Date)> observations,
        DateTimeOffset now)
    {
        if (expected is { Count: 0 })
            return new("Complete", []);
        if (provider?.UsesRegularSessionIntervals(granularity) != true ||
            schedule?.ResolveRegularSession is not { } resolve || expected is null)
            return new("Unknown", []);

        var intervals = observations.Select(row => (Bar: row.Event.Payload as AggregateBarPayload, row.Date))
            .Where(row => row.Bar is not null)
            .ToLookup(row => row.Date, row => (row.Bar!.StartTime, row.Bar.EndTime));
        var complete = new List<DateOnly>();
        var interval = granularity.ToTimeSpan();
        var hasUnknownSession = false;
        foreach (var date in expected)
        {
            var session = resolve(date);
            if (session is null || session.CloseTime <= session.OpenTime || session.CloseTime > now)
            {
                hasUnknownSession = true;
                continue;
            }

            var observed = intervals[date].ToHashSet();
            if (ContainsEveryInterval(observed, session.OpenTime, session.CloseTime, interval))
                complete.Add(date);
        }
        return new(hasUnknownSession ? "Unknown" : complete.Count == expected.Count ? "Complete" : "Partial", complete);
    }

    private static bool ContainsEveryInterval(
        HashSet<(DateTimeOffset, DateTimeOffset)> observed,
        DateTimeOffset open, DateTimeOffset close, TimeSpan interval)
    {
        for (var start = open; start < close; start += interval)
        {
            var end = start + interval < close ? start + interval : close;
            if (!observed.Contains((start, end)))
                return false;
        }
        return true;
    }
}
