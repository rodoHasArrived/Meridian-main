using System.Diagnostics;
using System.Runtime.CompilerServices;
using Meridian.Contracts.Monitoring;

namespace Meridian.Application.Monitoring;

/// <summary>
/// <see cref="IEventMetrics"/> decorator for the live pipeline that also records each reported
/// processing latency into the <c>mdc_processing_latency_microseconds</c> histogram (SLO-ING-001).
/// </summary>
/// <remarks>
/// The inner metrics keep the running mean, minimum and maximum behind
/// <c>mdc_average_latency_microseconds</c>; the histogram adds the percentiles the SLO is written
/// against. Only the composition root's live registration is decorated, so backfill runs, which use
/// run-scoped metrics, never reach the process-wide histogram.
/// </remarks>
public sealed class ProcessingLatencyHistogramEventMetrics : IEventMetrics
{
    private readonly IEventMetrics _inner;

    public ProcessingLatencyHistogramEventMetrics(IEventMetrics inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public long Published => _inner.Published;
    public long Dropped => _inner.Dropped;
    public long Integrity => _inner.Integrity;
    public long Trades => _inner.Trades;
    public long DepthUpdates => _inner.DepthUpdates;
    public long Quotes => _inner.Quotes;
    public long HistoricalBars => _inner.HistoricalBars;
    public double EventsPerSecond => _inner.EventsPerSecond;
    public double DropRate => _inner.DropRate;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncPublished() => _inner.IncPublished();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncDropped() => _inner.IncDropped();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncIntegrity() => _inner.IncIntegrity();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncTrades() => _inner.IncTrades();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncDepthUpdates() => _inner.IncDepthUpdates();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncQuotes() => _inner.IncQuotes();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void IncHistoricalBars() => _inner.IncHistoricalBars();

    public void RecordLatency(long startTimestamp)
    {
        _inner.RecordLatency(startTimestamp);

        var elapsed = Stopwatch.GetElapsedTime(startTimestamp);
        if (elapsed >= TimeSpan.Zero)
            PrometheusMetrics.RecordProcessingLatency(elapsed.TotalMicroseconds);
    }

    public void Reset() => _inner.Reset();

    public MetricsSnapshot GetSnapshot() => _inner.GetSnapshot();
}
