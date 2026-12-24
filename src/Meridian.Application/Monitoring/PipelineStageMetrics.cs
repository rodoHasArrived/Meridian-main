using System.Diagnostics;
using Prometheus;

namespace Meridian.Application.Monitoring;

/// <summary>
/// Time spent in each step that makes a stored event durable. The processing-latency histogram says that
/// the pipeline is slow; these say which step is. Recorded per batch or per checkpoint, never per event.
/// </summary>
internal static class PipelineStageMetrics
{
    // 100 µs to 60 s. A flush on a healthy disk takes a fraction of a millisecond and one on a failing
    // disk takes seconds, and both have to be readable from the same series.
    private static readonly double[] DurationBuckets =
        [0.0001, 0.00025, 0.0005, 0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60];

    private static readonly Histogram StageDuration = Prometheus.Metrics.CreateHistogram(
        "mdc_pipeline_stage_duration_seconds",
        "Time one durability step of the storage pipeline took, by stage",
        new HistogramConfiguration { LabelNames = ["stage"], Buckets = DurationBuckets });

    /// <summary>Validation, dedup lookup and WAL append of one batch.</summary>
    public static readonly Histogram.Child Admit = StageDuration.WithLabels("admit");

    /// <summary>WAL flush of one batch; on disk when it returns.</summary>
    public static readonly Histogram.Child WalFlush = StageDuration.WithLabels("wal_flush");

    /// <summary>Handing one batch to the sink.</summary>
    public static readonly Histogram.Child SinkAppend = StageDuration.WithLabels("sink_append");

    /// <summary>Flushing the data files to disk.</summary>
    public static readonly Histogram.Child SinkFlush = StageDuration.WithLabels("sink_flush");

    /// <summary>Writing and flushing the stored identities.</summary>
    public static readonly Histogram.Child DedupCommit = StageDuration.WithLabels("dedup_commit");

    /// <summary>Recording the committed position in the WAL.</summary>
    public static readonly Histogram.Child WalCommit = StageDuration.WithLabels("wal_commit");

    /// <summary>Events taken from the queue per batch.</summary>
    public static readonly Histogram BatchSize = Prometheus.Metrics.CreateHistogram(
        "mdc_pipeline_batch_events",
        "Events in one storage pipeline batch",
        new HistogramConfiguration { Buckets = [1, 2, 5, 10, 25, 50, 100, 200, 400, 1000, 5000] });

    /// <summary>Records the time since <paramref name="startTimestamp"/> and returns the current timestamp.</summary>
    public static long Observe(Histogram.Child stage, long startTimestamp)
    {
        var now = Stopwatch.GetTimestamp();
        stage.Observe(Stopwatch.GetElapsedTime(startTimestamp, now).TotalSeconds);
        return now;
    }
}
