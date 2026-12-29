using Meridian.Contracts.Domain.Models;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// Persists one non-empty session-date batch of historical bars. The returned path identifies
/// the committed batch for progress notifications; naming and durability belong to persistence.
/// </summary>
public interface IBackfillBarWriter
{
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
}
