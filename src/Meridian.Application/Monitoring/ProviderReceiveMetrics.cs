using Prometheus;

namespace Meridian.Application.Monitoring;

/// <summary>
/// How long after its exchange time a provider's data arrived, sampled from live trades and quotes. It
/// compares two machines' clocks, so it includes their difference: read it as a change over time.
/// </summary>
internal static class ProviderReceiveMetrics
{
    private static readonly Histogram ReceiveLag = Prometheus.Metrics.CreateHistogram(
        "mdc_provider_receive_lag_seconds",
        "Time from an event's exchange timestamp to the arrival of the provider message that carried it, by provider",
        new HistogramConfiguration
        {
            LabelNames = ["provider"],
            Buckets = [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 15, 60, 300, 1200]
        });

    private static readonly Counter EarlyEvents = Prometheus.Metrics.CreateCounter(
        "mdc_provider_receive_lag_negative_total",
        "Sampled events whose exchange timestamp was later than their arrival, which means the clocks disagree",
        new CounterConfiguration { LabelNames = ["provider"] });

    private static readonly Counter DroppedSamples = Prometheus.Metrics.CreateCounter(
        "mdc_quality_samples_dropped_total",
        "Live trades and quotes the data-quality monitor skipped because it was behind. Storage is not affected");

    public static void ObserveLag(string provider, double milliseconds)
    {
        if (milliseconds < 0)
            EarlyEvents.WithLabels(provider).Inc();
        else
            ReceiveLag.WithLabels(provider).Observe(milliseconds / 1_000);
    }

    public static void CountDroppedSample() => DroppedSamples.Inc();
}
