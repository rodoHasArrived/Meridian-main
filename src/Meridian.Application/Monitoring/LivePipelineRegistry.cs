using Meridian.Contracts.Pipeline;
using Meridian.DataIntegration.Monitoring;

namespace Meridian.Application.Monitoring;

/// <summary>What the API host reports about the pipeline that is ingesting market data.</summary>
public sealed record LivePipelineSource(
    Func<PipelineStatistics> Statistics,
    Func<ProviderLatencySummary> ProviderLatency);

/// <summary>
/// Process-wide hand-off of the running collector's pipeline to the API host.
/// </summary>
/// <remarks>
/// The collector and the API host compose separate service graphs, even when one process runs both
/// (<c>--mode desktop</c>), so the host's own <c>EventPipeline</c> is idle while the collector's
/// fills up. The collector publishes its pipeline here for as long as it runs; readers fall back to
/// the host's own while no collector runs in the process. Mirrors <c>ConnectionHealthRegistry</c>.
/// </remarks>
public sealed class LivePipelineRegistry
{
    private LivePipelineSource? _current;

    /// <summary>The registry shared by everything in this process.</summary>
    public static LivePipelineRegistry Process { get; } = new();

    /// <summary>The pipeline of the collector running in this process, if any.</summary>
    public LivePipelineSource? Current => Volatile.Read(ref _current);

    /// <summary>
    /// Publishes <paramref name="source"/> until the returned handle is disposed. Disposing clears
    /// the registry only if it still holds this source.
    /// </summary>
    public IDisposable Publish(LivePipelineSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Volatile.Write(ref _current, source);
        return new Publication(this, source);
    }

    /// <summary>
    /// Reads the live pipeline on each call, falling back to <paramref name="hostPipeline"/>.
    /// </summary>
    public Func<PipelineStatistics> StatisticsOr(Func<PipelineStatistics> hostPipeline)
    {
        ArgumentNullException.ThrowIfNull(hostPipeline);
        return () => (Current?.Statistics ?? hostPipeline)();
    }

    private sealed class Publication(LivePipelineRegistry registry, LivePipelineSource source) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Interlocked.CompareExchange(ref registry._current, null, source);
        }
    }
}
