using Meridian.DataIntegration.Monitoring.DataQuality;

namespace Meridian.Application.Monitoring;

/// <summary>
/// The process-wide readings the in-process service objectives are evaluated from. The Prometheus
/// client does not hand back histogram buckets or the per-symbol freshness behind them, so the same
/// observations are kept here in a form this process can read.
/// </summary>
public static partial class PrometheusMetrics
{
    private static SlaStatusSnapshot? _lastSlaSnapshot;

    /// <summary>The last freshness snapshot published by the monitor that observes the live feed.</summary>
    internal static SlaStatusSnapshot? LastSlaSnapshot => Volatile.Read(ref _lastSlaSnapshot);

    /// <summary>
    /// Buckets of the processing-latency histogram. A nested type, so the bounds are initialized before
    /// the histogram that reads them whatever order the compiler gives the partial files.
    /// </summary>
    internal static class ProcessingLatencyBuckets
    {
        /// <summary>Upper bounds in microseconds.</summary>
        internal static readonly double[] Bounds =
            [1, 5, 10, 25, 50, 100, 250, 500, 1000, 2500, 5000, 10000, 25000, 50000, 100000, 250000, 1000000,
                2500000, 5000000, 10000000, 30000000, 60000000];

        private static readonly long[] Counts = new long[Bounds.Length + 1];

        /// <summary>Observations per bucket since start; the last entry is above every bound.</summary>
        internal static long[] Read()
        {
            var counts = new long[Counts.Length];
            for (var i = 0; i < counts.Length; i++)
            {
                counts[i] = Interlocked.Read(ref Counts[i]);
            }

            return counts;
        }

        internal static void Count(double latencyMicroseconds)
        {
            var index = 0;
            while (index < Bounds.Length && latencyMicroseconds > Bounds[index])
            {
                index++;
            }

            Interlocked.Increment(ref Counts[index]);
        }
    }
}
