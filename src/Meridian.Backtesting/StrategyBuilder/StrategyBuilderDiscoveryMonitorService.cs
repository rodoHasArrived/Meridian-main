using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>What one pass of the discovery monitor did.</summary>
/// <param name="AsOf">Date the due screens were screened as of.</param>
/// <param name="Monitored">Saved screens with monitoring turned on.</param>
/// <param name="Ran">Screens rerun and recorded.</param>
/// <param name="Failed">Screens that could not run; each failure is recorded in the screen's history.</param>
/// <param name="NotDue">Screens already run for the date, or already attempted today.</param>
public sealed record StrategyBuilderDiscoveryMonitorPass(DateOnly AsOf, int Monitored, int Ran, int Failed, int NotDue);

/// <summary>
/// Reruns monitored saved screens once a day, as of the last completed UTC day, and records how each
/// shortlist changed in the screen's history. A run that changes membership, cannot read a
/// candidate it previously shortlisted, or fails is left awaiting review, which the operator inbox
/// surfaces.
/// </summary>
/// <remarks>
/// It only screens and records. It never places, stages or authorises an order, never changes a
/// portfolio, and never changes a frozen research population. A cancelled pass records nothing for
/// the screen it was running.
/// </remarks>
public sealed class StrategyBuilderDiscoveryMonitorService(
    StrategyBuilderDiscoveryService discovery,
    StrategyBuilderDiscoveryStore store,
    TimeProvider? clock = null,
    ILogger<StrategyBuilderDiscoveryMonitorService>? logger = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ILogger _logger = logger ?? NullLogger<StrategyBuilderDiscoveryMonitorService>.Instance;

    /// <summary>
    /// The date a scheduled run screens as of: the last completed UTC day. Today's daily bar is not
    /// final until the day ends, so it is not read.
    /// </summary>
    public static DateOnly MonitorDate(DateTimeOffset now) => DateOnly.FromDateTime(now.UtcDateTime).AddDays(-1);

    /// <summary>
    /// True when <paramref name="saved"/> has no complete run as of <paramref name="asOf"/> or later
    /// and the monitor has not already tried it today. A screen that failed today is not retried
    /// until tomorrow, so a broken screen is reported once a day rather than hammered.
    /// </summary>
    public static bool IsDue(StrategyBuilderDiscoverySavedScreen saved, DateTimeOffset now, DateOnly asOf)
    {
        ArgumentNullException.ThrowIfNull(saved);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var history = saved.History ?? [];
        if (history.Any(entry => entry.Trigger == StrategyBuilderDiscoveryRunTrigger.Scheduled && DateOnly.FromDateTime(entry.RanAt.UtcDateTime) == today))
            return false;
        return !history.Any(entry => entry.Error is null && entry.Complete && entry.AsOf >= asOf);
    }

    /// <summary>Reruns every monitored screen that is due.</summary>
    /// <exception cref="OperationCanceledException">The pass was cancelled; the screen it was running is not recorded.</exception>
    public async Task<StrategyBuilderDiscoveryMonitorPass> RunDueAsync(CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow();
        var asOf = MonitorDate(now);
        var monitored = await store.ListMonitoredScreensAsync(ct).ConfigureAwait(false);
        int ran = 0, failed = 0, notDue = 0;
        foreach (var saved in monitored)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsDue(saved, now, asOf))
            {
                notDue++;
                continue;
            }

            var monitor = saved.Monitor!;
            StrategyBuilderDiscoveryResponse result;
            try
            {
                result = await discovery.ScreenAsync(saved.Screen with { AsOf = asOf }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
            {
                _logger.LogWarning(ex, "Monitored discovery screen {ScreenId} could not run as of {AsOf}", saved.ScreenId, asOf);
                await store.RecordFailedRunAsync(monitor.TenantId, monitor.CompanyId, saved.ScreenId, asOf,
                    StrategyBuilderDiscoveryRunTrigger.Scheduled, $"The screen could not read its data ({ex.GetType().Name}).", ct).ConfigureAwait(false);
                failed++;
                continue;
            }

            if (result.Rows is null)
            {
                await store.RecordFailedRunAsync(monitor.TenantId, monitor.CompanyId, saved.ScreenId, asOf,
                    StrategyBuilderDiscoveryRunTrigger.Scheduled, result.Error ?? "The screen could not run.", ct).ConfigureAwait(false);
                failed++;
                continue;
            }

            if (await store.RecordRunAsync(monitor.TenantId, monitor.CompanyId, saved.ScreenId, result,
                    StrategyBuilderDiscoveryRunTrigger.Scheduled, ct).ConfigureAwait(false) is not null)
            {
                ran++;
            }
        }

        return new StrategyBuilderDiscoveryMonitorPass(asOf, monitored.Count, ran, failed, notDue);
    }
}
