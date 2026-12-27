using Meridian.Strategies.Models;

namespace Meridian.Strategies.Live;

public sealed partial class LiveTradingEngine
{
    // Guarded by _disposeSync, like the launch commit, so a run is either started or ended, not both.
    private readonly HashSet<string> _endedIdleRuns = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public bool IsExecuting(string runId) => _activeRuns.ContainsKey(runId);

    /// <inheritdoc/>
    public async Task<StrategyRunEntry?> EndIdleRunAsync(string runId, string reason, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        using var lease = TryEnterLaunch();
        if (lease is null)
            return null;
        lock (_disposeSync)
        {
            // This call holds one launch lease. Another means a start is under way, perhaps of this
            // run, and its result could be recorded over the ending.
            if (_activeRuns.ContainsKey(runId) || _activeLaunches > 1)
                return null;
            _endedIdleRuns.Add(runId);
        }

        var ended = false;
        try
        {
            var run = await _repository.GetRunByIdAsync(runId, ct).ConfigureAwait(false);
            if (run is null)
                return null;
            if (run.EndedAt is null)
            {
                run = run.Cancel(reason: reason) with { ActorId = actor };
                await _repository.RecordLifecycleEventAsync(run, StrategyRunLifecycleEventType.Cancelled, ct).ConfigureAwait(false);
                await RecordAuditAsync(run, "IdleRunEnded", "Completed", reason, CancellationToken.None).ConfigureAwait(false);
            }

            ended = true;
            return run;
        }
        finally
        {
            if (!ended)
            {
                lock (_disposeSync)
                    _endedIdleRuns.Remove(runId);
            }
        }
    }
}
