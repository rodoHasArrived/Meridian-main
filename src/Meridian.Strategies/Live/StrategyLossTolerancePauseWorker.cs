using System.Globalization;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Strategies.Live;

/// <summary>
/// Pauses a running paper or live run that passed its loss tolerance, when the deployment draft its
/// approval cited asks for that. A run whose draft asks for a warning, or that cited none, is left
/// alone.
/// </summary>
/// <remarks>
/// It reads a run each time the run retains an observation, by the same reading a person sees, and
/// pauses it through the same lifecycle command an operator uses. It cancels no order, closes no
/// position and resumes nothing. It works outside the run's own event loop: the pause takes the
/// session's control gate, which that loop must not wait for.
/// </remarks>
public sealed class StrategyLossTolerancePauseWorker(
    StrategyRunObservationSignal signal,
    IStrategyRepository repository,
    StrategyRunMonitoringService? monitoring,
    StrategyLifecycleManager? lifecycle,
    ILogger<StrategyLossTolerancePauseWorker> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    internal static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan WaitForControls = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WaitForPause = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (monitoring is null || lifecycle is null)
        {
            logger.LogWarning("This host cannot read or pause running strategies, so no run is paused at its loss tolerance.");
            return;
        }

        // Runs whose reading or pause failed, with the wait before the next attempt.
        var retries = new Dictionary<string, (DateTimeOffset Due, TimeSpan Wait)>(StringComparer.Ordinal);
        try
        {
            while (true)
            {
                await WaitForWorkAsync(retries, stoppingToken).ConfigureAwait(false);
                var due = new HashSet<string>(StringComparer.Ordinal);
                while (signal.Runs.TryRead(out var retained))
                    due.Add(retained);
                due.UnionWith(retries.Where(pair => pair.Value.Due <= _time.GetUtcNow()).Select(static pair => pair.Key));

                // Together and each bounded, so a run whose controls are stuck does not hold up another's pause.
                stoppingToken.ThrowIfCancellationRequested();
                var failures = await Task.WhenAll(due.Select(async runId =>
                    (RunId: runId, Failure: await TryPauseAsync(runId, stoppingToken).ConfigureAwait(false)))).ConfigureAwait(false);
                foreach (var (runId, failure) in failures)
                {
                    if (failure is null)
                    {
                        retries.Remove(runId);
                        continue;
                    }

                    var wait = retries.TryGetValue(runId, out var earlier)
                        ? TimeSpan.FromTicks(Math.Min(earlier.Wait.Ticks * 2, LongestRetry.Ticks))
                        : FirstRetry;
                    retries[runId] = (_time.GetUtcNow() + wait, wait);
                    logger.LogError(failure,
                        "Run {RunId} could not be read against its loss tolerance or paused for it. Trying again in {Wait}.", runId, wait);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping, which stops the runs too.
        }
    }

    private async Task<Exception?> TryPauseAsync(string runId, CancellationToken stoppingToken)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        patience.CancelAfter(WaitForControls);
        try
        {
            // The token ends the reading and the wait for the run's controls. A pause that began is
            // left to finish even if this stops waiting for it.
            await PauseIfAskedAsync(runId, patience.Token).WaitAsync(WaitForControls + WaitForPause, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            stoppingToken.ThrowIfCancellationRequested();
            return ex;
        }
    }

    private async Task WaitForWorkAsync(
        Dictionary<string, (DateTimeOffset Due, TimeSpan Wait)> retries, CancellationToken stoppingToken)
    {
        if (retries.Count == 0)
        {
            await signal.Runs.WaitToReadAsync(stoppingToken).ConfigureAwait(false);
            return;
        }

        var wait = retries.Values.Min(static retry => retry.Due) - _time.GetUtcNow();
        if (wait <= TimeSpan.Zero)
            return;
        using var either = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var ready = signal.Runs.WaitToReadAsync(either.Token).AsTask();
        await Task.WhenAny(ready, Task.Delay(wait, _time, either.Token)).ConfigureAwait(false);
        await either.CancelAsync().ConfigureAwait(false);
        // The channel allows one waiting reader, so this wait ends before the next begins.
        // Awaited as a plain task: a task with a result does not allow its exception to be suppressed.
        await ((Task)ready).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        stoppingToken.ThrowIfCancellationRequested();
    }

    /// <summary>Reads one run and pauses it when its draft asks for that. True when it was paused.</summary>
    internal async Task<bool> PauseIfAskedAsync(string runId, CancellationToken ct)
    {
        var run = await repository.GetRunByIdAsync(runId, ct).ConfigureAwait(false);
        // An earlier attempt paused the strategy and could not fully record it. The run cannot be resumed until that is put right.
        var unrecorded = run is
        {
            ActorId: StrategyLifecycleManager.LossTolerancePauseActorId,
            LastLifecycleEvent: StrategyRunLifecycleEventType.PauseRequested or StrategyRunLifecycleEventType.EvidencePersistenceFailed
        };
        if (run is null || run.EndedAt is not null || (run.TerminalStatus == StrategyRunStatus.Paused && !unrecorded))
            return false;

        var reading = await monitoring!.ReadAsync(run, scope: null, asOf: null, ct).ConfigureAwait(false);
        if (unrecorded && reading.Activity.Status == StrategyRunMonitoringTokens.ActivityPaused)
        {
            await lifecycle!.ReconcileExternalStateAsync(run.StrategyId, ct).ConfigureAwait(false);
            return true;
        }

        if (reading.Findings.Any(static finding => finding.Code == StrategyRunMonitoringTokens.FindingApprovalUnreadable))
            throw new InvalidOperationException("What the run was approved under cannot be read, so whether it asks for a pause is unknown.");
        if (reading.Activity.Status != StrategyRunMonitoringTokens.ActivityActive ||
            !StrategyRunMonitoringService.AsksForPause(reading.Tolerance, run))
        {
            return false;
        }

        var tolerance = reading.Tolerance;
        var fall = tolerance.MaxDrawdown!.Value;
        var reason = string.Create(CultureInfo.InvariantCulture,
            $"Paused automatically: the largest fall between day closes is {fall:0.00}, above the loss tolerance of {tolerance.LossTolerance:0.00} in deployment draft {tolerance.DraftId} revision {tolerance.DraftRevision}, which asks for a pause.");
        var outcome = await lifecycle!
            .PauseForLossToleranceAsync(run.StrategyId, runId, fall, reason, ct)
            .ConfigureAwait(false);
        if (outcome.State is not (OperationTerminalState.Succeeded or OperationTerminalState.CompletedWithWarnings))
        {
            // The lifecycle retained the failure, and the run's reading says that it is not paused.
            // The next observation can be a trading day away, so this is tried again on the worker's
            // own timing. Each attempt reads the run anew, so one paused or ended since is left alone.
            logger.LogCritical(
                "Run {RunId} passed its loss tolerance and its pause ended as {State}. Check the run and pause it by hand.", runId, outcome.State);
            throw new InvalidOperationException($"The pause ended as {outcome.State}, so the run is still running past its loss tolerance.");
        }

        logger.LogWarning("Run {RunId} was paused at a fall of {Fall}, past its loss tolerance of {LossTolerance}. The pause ended as {State}.",
            runId, fall, tolerance.LossTolerance, outcome.State);
        if (outcome.State == OperationTerminalState.CompletedWithWarnings)
            throw new InvalidOperationException("The run is paused and its pause was not fully recorded, so it cannot be resumed yet. The record is written again.");
        return true;
    }
}
