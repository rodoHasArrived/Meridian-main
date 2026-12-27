using System.Diagnostics;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Meridian;

/// <summary>
/// Builds the mapped endpoints in the background while the host is still starting.
/// <para>
/// ASP.NET Core builds every endpoint inside the first request, and generated request delegates
/// resolve the JSON contract of every request body type at that point. With about 2,000 routes that
/// made the first request, usually a health probe or the sign-in page, take over 3 seconds. The JSON
/// contracts are cached in the host's serializer options, so resolving them here leaves the first
/// request little to do. The endpoints built here are discarded; routing still builds its own.
/// </para>
/// </summary>
internal sealed class EndpointWarmup
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly ILogger _logger;

    private EndpointWarmup(IReadOnlyList<EndpointDataSource> sources, int workers, ILogger logger)
    {
        _logger = logger;
        // Not Task.Run(..., token): the task must complete normally when it is stopped before it starts.
        Completion = Task.Run(() => Build(sources, workers));
    }

    /// <summary>Completes when the warm-up ends. It never faults and is never cancelled.</summary>
    public Task Completion { get; }

    /// <summary>
    /// Half the processors, so the database checks and hosted services that start at the same time
    /// keep the rest. Zero on a single processor, where there is nothing to overlap.
    /// </summary>
    internal static int WorkersFor(int processorCount)
        => processorCount < 2 ? 0 : Math.Min(processorCount / 2, 4);

    /// <summary>
    /// Starts the warm-up, or returns null when <paramref name="workers"/> is zero. Call it after every
    /// route is mapped: ASP.NET Core refuses route conventions added once an endpoint has been built.
    /// </summary>
    public static EndpointWarmup? Start(IEnumerable<EndpointDataSource> sources, int workers, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(logger);
        return workers < 1 ? null : new EndpointWarmup(sources.ToArray(), workers, logger);
    }

    /// <summary>
    /// Starts no further route groups and waits for those being built, which use the host's services.
    /// </summary>
    public Task StopAsync()
    {
        _cancellation.Cancel();
        return Completion;
    }

    private void Build(IReadOnlyList<EndpointDataSource> sources, int workers)
    {
        var stopwatch = Stopwatch.StartNew();
        var endpointCount = 0;
        try
        {
            Parallel.ForEach(
                sources,
                new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = _cancellation.Token },
                source => Interlocked.Add(ref endpointCount, source.Endpoints.Count));
            _logger.LogDebug(
                "Built {EndpointCount} endpoints ahead of the first request in {ElapsedMs} ms",
                endpointCount,
                stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            // Routing builds the endpoints again for the first request and reports the same defect
            // there, so a failed warm-up costs only its benefit.
            _logger.LogWarning(exception, "Endpoints could not be built ahead of the first request");
        }
    }
}
