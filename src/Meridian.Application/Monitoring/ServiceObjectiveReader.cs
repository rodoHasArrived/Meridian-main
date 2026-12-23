using System.Globalization;
using Meridian.DataIntegration.Monitoring;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Storage.Archival;

namespace Meridian.Application.Monitoring;

/// <summary>One objective's reading: a value, or the reason there is none.</summary>
public readonly record struct ServiceObjectiveReading(double? Value, string? NotMeasuredReason)
{
    public static ServiceObjectiveReading Of(double value) => new(value, null);

    public static ServiceObjectiveReading Missing(string reason) => new(null, reason);
}

/// <summary>Supplies the current reading for each service objective.</summary>
public interface IServiceObjectiveReader
{
    /// <summary>Reads every objective this process can measure, keyed by objective id.</summary>
    IReadOnlyDictionary<string, ServiceObjectiveReading> Read(DateTimeOffset now);
}

/// <summary>
/// Reads the objectives from the process-wide metrics the <c>/metrics</c> endpoint exports, so the
/// in-process alerts and an external Prometheus judge the same observations. A metric that has
/// observed nothing is reported as not measured: an idle feed has no drop rate, and calling it 0%
/// would show a healthy objective nobody measured.
/// </summary>
public sealed class ProcessServiceObjectiveReader : IServiceObjectiveReader
{
    /// <summary>The freshness monitor publishes every 10 seconds; several missed cycles means it stopped.</summary>
    private static readonly TimeSpan SlaSnapshotMaxAge = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan LatencyWindow = TimeSpan.FromMinutes(5);

    /// <summary>Same floor as the Prometheus rule: 0.1 observations a second over the five-minute window.</summary>
    internal const long MinimumLatencySamples = 30;

    /// <summary>Age an objective treats as on target; see SLO-DF-001 in the objective registry.</summary>
    private const double OnTargetAgeMs = 60_000;

    private DateTimeOffset? _marketOpenSince;

    private readonly Queue<(DateTimeOffset At, long[] Counts)> _latencySamples = new();

    /// <inheritdoc />
    public IReadOnlyDictionary<string, ServiceObjectiveReading> Read(DateTimeOffset now)
    {
        var metrics = Meridian.Platform.Tracing.Metrics.GetCombinedSnapshot();
        var sla = PrometheusMetrics.LastSlaSnapshot;
        _marketOpenSince = sla is { IsMarketOpen: true } ? _marketOpenSince ?? now : null;
        var sinceOpen = now - (_marketOpenSince ?? now);
        return new Dictionary<string, ServiceObjectiveReading>(StringComparer.Ordinal)
        {
            ["SLO-ING-001"] = ReadLatency(now, PrometheusMetrics.ProcessingLatencyBuckets.Read()),
            ["SLO-ING-002"] = metrics.Core.Published + metrics.Core.Dropped > 0
                ? ServiceObjectiveReading.Of(metrics.Core.DropRate)
                : ServiceObjectiveReading.Missing("No events have been processed since this service started."),
            ["SLO-DC-001"] = ReadPassRate(ValidationMetrics.GetSnapshot()),
            ["SLO-DC-002"] = ReadFreshness(sla, now, sinceOpen, percentile: 1.0),
            ["SLO-AV-001"] = ServiceObjectiveReading.Missing(
                "A stopped service cannot report its own downtime. Prometheus measures this from outside."),
            ["SLO-DF-001"] = ReadFreshness(sla, now, sinceOpen, percentile: 0.95),
            ["SLO-ST-001"] = ServiceObjectiveReading.Of(WriteAheadLog.CorruptedRecordsSinceStart),
            ["SLO-PC-001"] = ReadCircuitBreaker(metrics.Resubscription, sla),
            ["SLO-RC-001"] = ReconciliationHealth.Read(ReconciliationHealth.Worst)
        };
    }

    internal static ServiceObjectiveReading ReadPassRate(ValidationMetricsSnapshot snapshot) =>
        snapshot.TotalValidated > 0
            ? ServiceObjectiveReading.Of(snapshot.PassRatePercent)
            : ServiceObjectiveReading.Missing("No events have been validated since this service started.");

    /// <summary>
    /// Age of the newest event at the given percentile of symbols. A symbol inside its own freshness
    /// allowance counts as on target, so a thinly traded name is not judged as a liquid one. An age never
    /// exceeds the time this process has seen the market open, so the overnight gap is not a stalled feed.
    /// </summary>
    internal static ServiceObjectiveReading ReadFreshness(
        SlaStatusSnapshot? snapshot, DateTimeOffset now, TimeSpan sinceOpen, double percentile)
    {
        if (snapshot is null || snapshot.TotalSymbols == 0)
        {
            return ServiceObjectiveReading.Missing("No live feed is being monitored.");
        }

        if (now - snapshot.Timestamp > SlaSnapshotMaxAge)
        {
            return ServiceObjectiveReading.Missing(string.Create(
                CultureInfo.InvariantCulture,
                $"The freshness monitor last reported at {snapshot.Timestamp.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC."));
        }

        if (!snapshot.IsMarketOpen)
        {
            return ServiceObjectiveReading.Missing("The market is closed.");
        }

        var ages = snapshot.SymbolStatuses
            .Where(static status => status.IsWithinMarketHours && status.State != SlaState.NoData)
            .Select(status => Math.Min(
                status.FreshnessMs <= status.ThresholdSeconds * 1000d ? Math.Min(status.FreshnessMs, OnTargetAgeMs) : status.FreshnessMs,
                sinceOpen.TotalMilliseconds))
            .Order()
            .ToArray();
        if (ages.Length == 0)
        {
            return ServiceObjectiveReading.Missing("The monitored symbols have only just been subscribed.");
        }

        // Nearest rank: always an age some symbol actually has.
        return ServiceObjectiveReading.Of(ages[Math.Max(0, (int)Math.Ceiling(percentile * ages.Length) - 1)]);
    }

    internal static ServiceObjectiveReading ReadCircuitBreaker(
        Meridian.Core.Subscriptions.Models.ResubscriptionMetricsSnapshot snapshot,
        SlaStatusSnapshot? sla) =>
        // The breaker rests at Closed when nothing has ever connected, which proves nothing. A monitored
        // symbol alone is not a connection: failed subscriptions are monitored too. An event is.
        snapshot.ResubscribeAttempts == 0 && snapshot.CircuitBreakerOpens == 0
            && sla?.SymbolStatuses.Any(static status => status.LastEventTime > DateTimeOffset.MinValue) != true
            ? ServiceObjectiveReading.Missing("No live feed has delivered data since this service started.")
            : ServiceObjectiveReading.Of((int)snapshot.CurrentCircuitState);

    internal ServiceObjectiveReading ReadLatency(DateTimeOffset now, long[] counts)
    {
        _latencySamples.Enqueue((now, counts));
        // Keep one sample at or before the window start so the difference spans the whole window.
        while (_latencySamples.Count > 2 && now - _latencySamples.ElementAt(1).At >= LatencyWindow)
        {
            _latencySamples.Dequeue();
        }

        var baseline = _latencySamples.Peek().Counts;
        var window = new long[counts.Length];
        for (var i = 0; i < counts.Length; i++)
        {
            window[i] = counts[i] - baseline[i];
        }

        var total = window.Sum();
        return total < MinimumLatencySamples
            ? ServiceObjectiveReading.Missing("Too few events in the last five minutes to measure a 99th percentile.")
            : ServiceObjectiveReading.Of(Quantile(window, total, 0.99));
    }

    /// <summary>Linear interpolation inside the bucket, the same estimate as Prometheus' histogram_quantile.</summary>
    private static double Quantile(long[] window, long total, double quantile)
    {
        var bounds = PrometheusMetrics.ProcessingLatencyBuckets.Bounds;
        var rank = quantile * total;
        double cumulative = 0;
        for (var i = 0; i < bounds.Length; i++)
        {
            if (window[i] > 0 && cumulative + window[i] >= rank)
            {
                var lower = i == 0 ? 0 : bounds[i - 1];
                return lower + (bounds[i] - lower) * ((rank - cumulative) / window[i]);
            }

            cumulative += window[i];
        }

        return bounds[^1];
    }
}
