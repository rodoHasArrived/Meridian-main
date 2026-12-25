using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Strategies.Services;

/// <summary>
/// How long the decision-trace history of a run is kept after the run ended. Bound from
/// <see cref="SectionName"/>. Unset by default, which keeps every history, as before this policy
/// existed.
/// </summary>
public sealed class StrategyDecisionTraceRetentionOptions
{
    /// <summary>Configuration section the composition root binds these options from.</summary>
    public const string SectionName = "Strategies:DecisionTraceRetention";

    /// <summary>Longest retention that can be configured, in days.</summary>
    public const int MaxRetainDays = 36_500;

    /// <summary>Longest interval between two sweeps, in hours.</summary>
    public const int MaxSweepIntervalHours = 24 * 7;

    /// <summary>
    /// Days a run's decision trace is kept after the run ended (completed, failed or cancelled).
    /// <see langword="null"/> keeps every trace. A run that has not ended, including a paused run,
    /// keeps its trace whatever this says.
    /// </summary>
    public int? RetainDaysAfterRunEnd { get; set; }

    /// <summary>
    /// When false, the default, the trace of a <see cref="RunType.Live"/> run is kept whatever
    /// <see cref="RetainDaysAfterRunEnd"/> says: it explains why real orders were sent and may be
    /// asked for long after backtest and paper traces stop being useful. Set it to true to apply the
    /// same retention to live runs.
    /// </summary>
    public bool IncludeLiveRuns { get; set; }

    /// <summary>Hours between two retention sweeps while a retention is configured.</summary>
    public int SweepIntervalHours { get; set; } = 24;

    /// <summary>True when no retention is configured, so nothing is ever removed.</summary>
    public bool KeepsAll => RetainDaysAfterRunEnd is null;

    /// <summary>Refuses a retention or interval outside its supported range.</summary>
    /// <returns>These options, so a composition root can validate where it binds.</returns>
    /// <exception cref="InvalidOperationException">A value is outside its supported range.</exception>
    public StrategyDecisionTraceRetentionOptions Validate()
    {
        if (RetainDaysAfterRunEnd is { } days && (days < 1 || days > MaxRetainDays))
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                $"{SectionName}:{nameof(RetainDaysAfterRunEnd)} must be between 1 and {MaxRetainDays} days when it is set; '{days}' is not. Leave it unset to keep every decision trace."));
        }

        if (SweepIntervalHours < 1 || SweepIntervalHours > MaxSweepIntervalHours)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                $"{SectionName}:{nameof(SweepIntervalHours)} must be between 1 and {MaxSweepIntervalHours} hours; '{SweepIntervalHours}' is not."));
        }

        return this;
    }
}

/// <summary>What one retention sweep did.</summary>
/// <param name="Applied">False when no retention is configured or the store cannot be swept; nothing was removed.</param>
/// <param name="Examined">Histories the sweep could attribute to a run.</param>
/// <param name="Deleted">Histories removed because their run ended before the cutoff.</param>
/// <param name="KeptNotExpired">Histories kept because their run has not ended, or ended after the cutoff.</param>
/// <param name="KeptUnknownRun">Histories kept because the run store does not know their run.</param>
/// <param name="Failed">Histories that should have been removed but could not be; the next sweep retries them.</param>
/// <param name="Note">Why the sweep was not applied, when it was not.</param>
/// <param name="KeptLiveRun">
/// Histories of live runs kept because <see cref="StrategyDecisionTraceRetentionOptions.IncludeLiveRuns"/> is false.
/// </param>
public sealed record StrategyDecisionTraceRetentionResult(
    bool Applied,
    int Examined,
    int Deleted,
    int KeptNotExpired,
    int KeptUnknownRun,
    int Failed,
    string? Note = null,
    int KeptLiveRun = 0);

/// <summary>
/// Applies <see cref="StrategyDecisionTraceRetentionOptions"/> to the histories of a
/// <see cref="JsonlStrategyDecisionTraceStore"/>: a history is removed only when the run store
/// records its run as ended (completed, failed or cancelled) longer ago than the retention. A run
/// that is still active or paused, a run the run store does not know, and a file the store cannot
/// attribute to a run are always kept, and so is a live run unless
/// <see cref="StrategyDecisionTraceRetentionOptions.IncludeLiveRuns"/> is set.
/// </summary>
public sealed class StrategyDecisionTraceRetention
{
    private readonly JsonlStrategyDecisionTraceStore? _store;
    private readonly IStrategyRepository _runs;
    private readonly StrategyDecisionTraceRetentionOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<StrategyDecisionTraceRetention> _logger;

    /// <param name="store">The history to sweep. Null when the host keeps traces in a store this policy cannot sweep.</param>
    public StrategyDecisionTraceRetention(
        JsonlStrategyDecisionTraceStore? store,
        IStrategyRepository runs,
        StrategyDecisionTraceRetentionOptions options,
        TimeProvider? time = null,
        ILogger<StrategyDecisionTraceRetention>? logger = null)
    {
        _store = store;
        _runs = runs ?? throw new ArgumentNullException(nameof(runs));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Validate();
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger<StrategyDecisionTraceRetention>.Instance;
    }

    /// <summary>The policy this sweep applies.</summary>
    public StrategyDecisionTraceRetentionOptions Options => _options;

    /// <summary>Removes the histories of runs that ended before the retention cutoff.</summary>
    public async Task<StrategyDecisionTraceRetentionResult> SweepAsync(CancellationToken ct = default)
    {
        if (_options.RetainDaysAfterRunEnd is not { } days)
            return new(false, 0, 0, 0, 0, 0, "No decision trace retention is configured; every trace is kept.");
        if (_store is null)
            return new(false, 0, 0, 0, 0, 0, "The host's decision trace store cannot be swept; every trace is kept.");

        var cutoff = _time.GetUtcNow() - TimeSpan.FromDays(days);
        var runIds = await _store.ListRunIdsAsync(ct).ConfigureAwait(false);
        if (runIds.Count == 0)
            return new(true, 0, 0, 0, 0, 0);

        var known = (await _runs.GetRunsByIdsAsync(runIds, ct).ConfigureAwait(false))
            .ToDictionary(static run => run.RunId, StringComparer.Ordinal);
        int deleted = 0, notExpired = 0, unknown = 0, failed = 0, live = 0;
        foreach (var runId in runIds)
        {
            ct.ThrowIfCancellationRequested();
            if (!known.TryGetValue(runId, out var run))
            {
                unknown++;
                continue;
            }

            if (!HasEnded(run) || run.EndedAt is not { } endedAt || endedAt > cutoff)
            {
                notExpired++;
                continue;
            }

            if (run.RunType == RunType.Live && !_options.IncludeLiveRuns)
            {
                live++;
                continue;
            }

            try
            {
                if (await _store.DeleteAsync(runId, ct).ConfigureAwait(false))
                    deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
                _logger.LogWarning(ex, "Decision trace of run {RunId} is past its retention but could not be removed; the next sweep retries it", runId);
            }
        }

        if (deleted > 0 || failed > 0)
        {
            _logger.LogInformation(
                "Decision trace retention removed {Deleted} trace(s) of runs that ended before {Cutoff}; {Failed} could not be removed, {Kept} kept, {Unknown} kept for runs the run store does not know, {Live} kept for live runs",
                deleted, cutoff, failed, notExpired, unknown, live);
        }

        return new(true, runIds.Count, deleted, notExpired, unknown, failed, KeptLiveRun: live);
    }

    private static bool HasEnded(StrategyRunEntry run) =>
        StrategyRunRepositoryOrdering.MapStatus(run) is StrategyRunStatus.Completed or StrategyRunStatus.Failed or StrategyRunStatus.Cancelled;
}
