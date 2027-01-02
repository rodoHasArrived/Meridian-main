using Meridian.Contracts.Domain.Models;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>A write can retain evidence even when the adjusted series cannot switch to the new prices.</summary>
public enum DailyRefreshOutcome
{
    Recorded,
    FullRefreshRequired
}

/// <summary>
/// Persists one non-empty session-date batch of historical bars. The returned path identifies
/// the committed batch for progress notifications; naming and durability belong to persistence.
/// </summary>
public interface IBackfillBarWriter
{
    /// <summary>
    /// Checks local receipts for an unresolved price adjustment on a series this
    /// job can request. A gap scan alone cannot show that its prices are comparable.
    /// </summary>
    bool HasPendingAdjustment(string symbol, DateOnly to, Func<string, string?, HistoricalPriceBasis, bool> serves,
        CancellationToken ct = default) => false;

    Task<string> WriteAsync(
        DataGranularity granularity,
        IReadOnlyList<HistoricalBar> bars,
        string fallbackSource,
        CancellationToken ct = default);

    /// <summary>
    /// Records what one request of a refreshing download returned, after its bars were written, so
    /// that readers can tell when a whole adjusted series was fetched again. Optional.
    /// </summary>
    Task RecordDownloadAsync(
        string downloadId,
        DateOnly from,
        DateOnly to,
        IReadOnlyList<HistoricalBar> bars,
        string fallbackSource,
        CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Links receipts across the different sessions written by one refresh.</summary>
    Task RecordDownloadAsync(
        string downloadId, DateOnly from, DateOnly to, DateTimeOffset startedAtUtc,
        IReadOnlyList<HistoricalBar> bars, string fallbackSource, CancellationToken ct = default)
        => RecordDownloadAsync(downloadId, from, to, bars, fallbackSource, ct);

    /// <summary>Disqualifies a partial request from establishing a whole adjusted series for this symbol and job.</summary>
    Task RecordIncompleteDownloadAsync(
        string downloadId, string symbol, DateOnly from, DateOnly to, DateTimeOffset startedAtUtc,
        IReadOnlyList<HistoricalBar> bars, string fallbackSource, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// The completed sessions have been checked against the expected dates.
    /// Retain any open tail to prevent a partial adjusted price replacement.
    /// </summary>
    async Task<DailyRefreshOutcome> RecordDailyWindowsAsync(
        string downloadId, DateOnly from, DateOnly to, DateOnly jobFrom, DateOnly jobTo, DateTimeOffset startedAtUtc,
        IReadOnlyList<HistoricalBar> bars, string fallbackSource, CancellationToken ct = default)
    {
        if (!bars.Any(static bar => bar.AggregateWindow is { IsPartial: true }))
            await RecordDownloadAsync(downloadId, from, to, startedAtUtc, bars, fallbackSource, ct).ConfigureAwait(false);
        return DailyRefreshOutcome.Recorded;
    }
}
