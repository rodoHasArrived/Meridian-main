using System.Reflection;
using Meridian.Storage.Interfaces;
using Prometheus;

namespace Meridian.Storage.Sinks;

/// <summary>Metrics shared by every storage sink, labelled by the sink's registered ID.</summary>
internal static class StorageSinkMetrics
{
    /// <summary>
    /// Failed write attempts of a sink, and events it was not offered because its circuit was
    /// open. The affected data is retained for retry, so this counts attempts, not lost events; a
    /// sustained rise means the sink is not accepting writes.
    /// </summary>
    public static readonly Counter WriteFailures = Metrics.CreateCounter(
        "mdc_sink_write_failures_total",
        "Storage sink writes that failed or were skipped while its circuit was open (the affected data is retained for retry)",
        new CounterConfiguration { LabelNames = ["sink"] });

    /// <summary>Events recorded for a sink that has not stored them yet.</summary>
    public static readonly Gauge UndeliveredEvents = Metrics.CreateGauge(
        "mdc_sink_undelivered_events",
        "Events recorded for a storage sink that has not stored them yet",
        new GaugeConfiguration { LabelNames = ["sink"] });

    /// <summary>The ID the sink registers under (for example <c>parquet</c>), or its type name.</summary>
    public static string LabelFor(IStorageSink sink) =>
        sink.GetType().GetCustomAttribute<StorageSinkAttribute>()?.Id ?? sink.GetType().Name;
}
