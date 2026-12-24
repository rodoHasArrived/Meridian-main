using System.Diagnostics;
using Prometheus;

namespace Meridian.Application.Monitoring;

/// <summary>A durable step of the live pipeline that waits on the disk.</summary>
public enum PipelinePhase : byte
{
    /// <summary>Making a batch durable in the write-ahead log.</summary>
    WalSync,

    /// <summary>Flushing and syncing the storage sink's files.</summary>
    SinkSync,

    /// <summary>Confirming stored identities in the dedup ledger.</summary>
    DedupCommit,

    /// <summary>Acknowledging stored events in the write-ahead log.</summary>
    WalCommit
}

/// <summary>
/// Durations of the live pipeline's durable steps. <c>mdc_processing_latency_microseconds</c> says
/// that events are slow; this says which disk operation they waited for.
/// </summary>
public static class PipelinePhaseMetrics
{
    private static readonly Histogram Duration = Metrics.CreateHistogram(
        "mdc_pipeline_phase_duration_seconds",
        "Time the live pipeline spent in each durable persistence step",
        new HistogramConfiguration
        {
            LabelNames = ["phase"],
            // 100 µs (enterprise SSD) to about 6.5 s (a stalled volume).
            Buckets = Histogram.ExponentialBuckets(0.0001, 2, 17)
        });

    // Resolved once: WithLabels is a dictionary lookup, and this runs for every batch.
    private static readonly Histogram.Child[] Phases =
    [
        Duration.WithLabels("wal_sync"),
        Duration.WithLabels("sink_sync"),
        Duration.WithLabels("dedup_commit"),
        Duration.WithLabels("wal_commit")
    ];

    /// <summary>Records the time since <paramref name="startedTimestamp"/> (a <see cref="Stopwatch"/> timestamp).</summary>
    public static void Record(PipelinePhase phase, long startedTimestamp) =>
        Phases[(int)phase].Observe(Stopwatch.GetElapsedTime(startedTimestamp).TotalSeconds);
}
