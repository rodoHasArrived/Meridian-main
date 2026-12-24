using Prometheus;

namespace Meridian.Infrastructure.Resilience;

/// <summary>Metrics shared by every WebSocket receive loop, labelled by provider name.</summary>
internal static class WebSocketMetrics
{
    /// <summary>
    /// Time the receive loop spends in the provider's message handler. The loop reads nothing
    /// while the handler runs, so a sustained rise means frames are backing up in the socket.
    /// </summary>
    public static readonly Histogram MessageHandlingSeconds = Metrics.CreateHistogram(
        "mdc_websocket_message_handling_seconds",
        "Time spent parsing and dispatching one received WebSocket message; the socket is not read meanwhile",
        new HistogramConfiguration
        {
            LabelNames = ["provider"],
            // 10 us to about 2.6 s.
            Buckets = Histogram.ExponentialBuckets(0.00001, 4, 10)
        });
}
