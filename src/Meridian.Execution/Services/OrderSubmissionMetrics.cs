using System.Diagnostics;
using Prometheus;

namespace Meridian.Execution.Services;

/// <summary>
/// How long an order takes from submission to its recorded outcome: the wait for earlier orders, the
/// pre-trade checks, every durable journal write and the gateway call.
/// </summary>
internal static class OrderSubmissionMetrics
{
    private static readonly Histogram Duration = Prometheus.Metrics.CreateHistogram(
        "mdc_order_submit_duration_seconds",
        "Time from order submission to its recorded outcome, by outcome",
        new HistogramConfiguration
        {
            LabelNames = ["outcome"],
            Buckets = [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30]
        });

    private static readonly Histogram.Child Accepted = Duration.WithLabels("accepted");
    private static readonly Histogram.Child Refused = Duration.WithLabels("refused");

    public static void Observe(bool accepted, long startTimestamp) =>
        (accepted ? Accepted : Refused).Observe(Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds);
}
