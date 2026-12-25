using System.Collections.Concurrent;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.FSharp.Trading;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Storage;

namespace Meridian.Strategies.Services;

/// <summary>
/// Manages registered live strategies and returns verified terminal receipts for every admitted
/// lifecycle command. Intent is retained before external state changes so recovery can reconcile
/// an already-completed external action without repeating it.
/// </summary>
[ImplementsAdr("ADR-016", "Strategies pillar — strategy lifecycle orchestration")]
public sealed class StrategyLifecycleManager : IAsyncDisposable
{
    private const string LifecycleActorId = "strategy-lifecycle-manager";

    private readonly IStrategyRepository _repository;
    private readonly ILogger<StrategyLifecycleManager> _logger;
    private readonly IPromotionRecordStore? _promotionRecordStore;
    private readonly ExecutionOperatorControlService? _operatorControls;
    private readonly BrokerageConfiguration? _brokerageConfiguration;
    private readonly IStrategyRetirementStore? _retirements;
    private readonly Dictionary<string, (ILiveStrategy Strategy, StrategyRunEntry? CurrentRun)> _registered = new();
    private readonly Dictionary<string, SessionBinding> _sessions = new();
    // Replaced engine instances must not stay alive solely to remember their binding mode.
    private readonly ConditionalWeakTable<ILiveStrategy, object> _runBoundStrategies = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _commandGates =
        new(StringComparer.Ordinal);
    // Runs a retirement is stopping and has not yet marked retired, with how many retirements hold each.
    private readonly ConcurrentDictionary<string, int> _retiringRuns = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>Creates a new lifecycle manager.</summary>
    public StrategyLifecycleManager(
        IStrategyRepository repository,
        ILogger<StrategyLifecycleManager> logger)
        : this(repository, logger, null)
    {
    }

    /// <summary>Creates a manager with the authority required to revalidate live recovery.</summary>
    /// <param name="retirements">
    /// Retirement post-mortems: a retired run is never resumed or recovered. Null on hosts without
    /// retirement, where no run is retired.
    /// </param>
    public StrategyLifecycleManager(
        IStrategyRepository repository,
        ILogger<StrategyLifecycleManager> logger,
        IPromotionRecordStore? promotionRecordStore,
        ExecutionOperatorControlService? operatorControls = null,
        BrokerageConfiguration? brokerageConfiguration = null,
        IStrategyRetirementStore? retirements = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _promotionRecordStore = promotionRecordStore;
        _operatorControls = operatorControls;
        _brokerageConfiguration = brokerageConfiguration;
        _retirements = retirements;
    }

    /// <summary>Registers a strategy so it can be controlled by this manager.</summary>
    public void Register(ILiveStrategy strategy)
        => Register(strategy, null);

    /// <summary>Registers a restored strategy together with its retained control state.</summary>
    public void Register(ILiveStrategy strategy, StrategyRunEntry? currentRun)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        if (currentRun is not null &&
            !string.Equals(currentRun.StrategyId, strategy.StrategyId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The retained run belongs to a different strategy.", nameof(currentRun));
        }

        lock (_lock)
        {
            RequireReplaceableRegistration(strategy);
            var sameInstance = _registered.TryGetValue(strategy.StrategyId, out var existing) &&
                               ReferenceEquals(existing.Strategy, strategy);
            if (sameInstance && currentRun is null)
            {
                return;
            }

            if (sameInstance && currentRun is not null && existing.CurrentRun?.RunId != currentRun.RunId &&
                ((existing.CurrentRun is not null && strategy.Status is not (StrategyStatus.Registered or StrategyStatus.Stopped)) ||
                 (_commandGates.TryGetValue(strategy.StrategyId, out var commandGate) && commandGate.CurrentCount == 0)))
            {
                throw new InvalidOperationException("An active strategy cannot be rebound to another run.");
            }

            if (_sessions.TryGetValue(strategy.StrategyId, out var session) && session.Active &&
                currentRun?.RunId != session.RunId)
            {
                throw new InvalidOperationException("An active session cannot be rebound to another run.");
            }

            _registered[strategy.StrategyId] = (strategy, currentRun);
            if (!sameInstance)
            {
                _sessions.Remove(strategy.StrategyId);
            }
            if (currentRun is null)
                _runBoundStrategies.Remove(strategy);
            else
                _runBoundStrategies.GetValue(strategy, static _ => new object());
        }

        _logger.LogInformation("Strategy registered: {StrategyId} ({Name})", strategy.StrategyId, strategy.Name);
    }

    /// <summary>
    /// Binds controls to the engine-owned run. Only one instance of a strategy may be active;
    /// stop must use its session so admitted fills and metrics are retained before the receipt.
    /// </summary>
    internal void RegisterSession(
        ILiveStrategy strategy,
        StrategyRunEntry run,
        Func<CancellationToken, Task<VerifiedOperationOutcome>> stop,
        SemaphoreSlim? controlGate = null,
        Func<bool>? canControl = null)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(stop);
        if (run.StrategyId != strategy.StrategyId)
        {
            throw new ArgumentException("The retained run belongs to a different strategy.", nameof(run));
        }
        lock (_lock)
        {
            if (_sessions.TryGetValue(strategy.StrategyId, out var session) && session.Active)
            {
                throw new InvalidOperationException($"Strategy '{strategy.StrategyId}' already has an active session.");
            }

            RequireReplaceableRegistration(strategy);
            _registered[strategy.StrategyId] = (strategy, run);
            _sessions[strategy.StrategyId] = new SessionBinding(run.RunId, stop, true, controlGate, canControl,
                run.PaperFillPricing);
            _runBoundStrategies.GetValue(strategy, static _ => new object());
        }
    }

    internal void MarkSessionEnded(string strategyId, string runId)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(strategyId, out var session) && session.RunId == runId)
            {
                _sessions[strategyId] = session with { Active = false };
            }
        }
    }

    private void RequireReplaceableRegistration(ILiveStrategy strategy)
    {
        if (_registered.TryGetValue(strategy.StrategyId, out var existing) &&
            !ReferenceEquals(existing.Strategy, strategy) &&
            ((_sessions.TryGetValue(strategy.StrategyId, out var session) && session.Active) ||
             existing.Strategy.Status is not (StrategyStatus.Registered or StrategyStatus.Stopped) ||
             (_commandGates.TryGetValue(strategy.StrategyId, out var gate) && gate.CurrentCount == 0)))
        {
            throw new InvalidOperationException(
                $"Strategy '{strategy.StrategyId}' already has an active instance. Stop its current run before registering another.");
        }
    }

    /// <summary>Releases an engine-owned instance after its execution and controls have drained.</summary>
    internal async Task UnregisterAsync(ILiveStrategy strategy)
    {
        var gate = _commandGates.GetOrAdd(strategy.StrategyId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_lock)
            {
                _runBoundStrategies.Remove(strategy);
                if (_registered.TryGetValue(strategy.StrategyId, out var current) &&
                    ReferenceEquals(current.Strategy, strategy))
                {
                    _registered.Remove(strategy.StrategyId);
                    _sessions.Remove(strategy.StrategyId);
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Starts a strategy and returns its retained terminal operation receipt.</summary>
    public Task<VerifiedOperationOutcome> StartAsync(
        string strategyId,
        IExecutionContext ctx,
        RunType runType,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(strategyId);
        ArgumentNullException.ThrowIfNull(ctx);
        return ExecuteSerializedAsync(
            strategyId,
            ct,
            token => WithSessionControlAsync(strategyId, token,
                sessionToken => StartCoreAsync(strategyId, ctx, runType, sessionToken)));
    }

    /// <summary>Resumes the exact engine-owned instance and retained run under the strategy command gate.</summary>
    internal Task<VerifiedOperationOutcome?> ResumeRunAsync(
        ILiveStrategy strategy,
        string runId,
        IExecutionContext ctx,
        RunType runType,
        CancellationToken ct = default,
        Func<bool>? canResume = null)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(ctx);
        return ExecuteSerializedAsync<VerifiedOperationOutcome?>(strategy.StrategyId, ct,
            token => WithSessionControlAsync<VerifiedOperationOutcome?>(strategy.StrategyId, token, async sessionToken =>
        {
            if (canResume?.Invoke() == false)
            {
                return null;
            }

            var run = await _repository.GetRunByIdAsync(runId, sessionToken).ConfigureAwait(false);
            if (run is null ||
                !string.Equals(run.StrategyId, strategy.StrategyId, StringComparison.Ordinal) ||
                run.RunType != runType || run.EndedAt.HasValue ||
                run.TerminalStatus != StrategyRunStatus.Paused)
            {
                throw new InvalidOperationException("The requested run no longer has resumable paused evidence.");
            }

            lock (_lock)
            {
                if (!_registered.TryGetValue(strategy.StrategyId, out var registered) ||
                    !ReferenceEquals(registered.Strategy, strategy) || registered.CurrentRun?.RunId != runId)
                {
                    throw new InvalidOperationException("The requested run is no longer bound to this strategy instance.");
                }
                _registered[strategy.StrategyId] = (strategy, run);
                _runBoundStrategies.GetValue(strategy, static _ => new object());
            }

            // Carry the pair directly into the command. A concurrent registration of another
            // run of this strategy must never redirect the external action or its evidence.
            return await StartCoreAsync(
                strategy.StrategyId, ctx, runType, sessionToken, (strategy, run)).ConfigureAwait(false);
        }, requireAdmission: false));
    }

    private async Task<VerifiedOperationOutcome> StartCoreAsync(
        string strategyId,
        IExecutionContext ctx,
        RunType runType,
        CancellationToken ct,
        (ILiveStrategy Strategy, StrategyRunEntry? CurrentRun)? boundEntry = null)
    {
        var (strategy, priorRun) = boundEntry ?? await GetRegisteredEntryWithHistoryAsync(strategyId, ct)
            .ConfigureAwait(false);
        bool hasSession;
        SessionBinding? session;
        lock (_lock)
        {
            hasSession = _sessions.TryGetValue(strategyId, out session);
        }

        var resumesPausedRun = strategy.Status == StrategyStatus.Paused;
        if (priorRun?.TerminalStatus == StrategyRunStatus.Paused && !resumesPausedRun)
        {
            throw new InvalidOperationException(
                $"Strategy '{strategyId}' must restore its retained paused control state before an explicit resume.");
        }

        if (hasSession && strategy.Status != StrategyStatus.Paused)
        {
            throw new InvalidOperationException(
                $"Strategy '{strategyId}' is engine-owned. Resume a paused session or launch a new run through the engine.");
        }

        if (resumesPausedRun)
        {
            if (priorRun is null)
            {
                throw new InvalidOperationException(
                    $"Strategy '{strategyId}' cannot resume without a retained current run.");
            }

            if (priorRun.RunType != runType)
            {
                throw new InvalidOperationException(
                    $"Strategy '{strategyId}' must resume its retained {priorRun.RunType} run. " +
                    "Use the promotion workflow to approve a different run type.");
            }

            // Restoring a paused run retains nothing, so the entry read back above can predate how
            // this host prices the fills made after the resume. The session's value already combines
            // both.
            if (session is { PaperFillPricing: { } pricing } && session.RunId == priorRun.RunId)
                priorRun = priorRun with { PaperFillPricing = pricing };
        }

        var startTransition = StrategyLifecycleInterop.EvaluateStart(
            strategy.Status.ToString(), strategy.FaultReason ?? string.Empty);
        if (!startTransition.IsValid)
        {
            throw new InvalidOperationException(startTransition.Reason);
        }

        var recoveryAttempt = !resumesPausedRun && priorRun is not null &&
                              (strategy.Status == StrategyStatus.Stopped || priorRun.EndedAt.HasValue ||
                               priorRun.LastLifecycleEvent == StrategyRunLifecycleEventType.RecoveryAttempted);
        if ((resumesPausedRun || recoveryAttempt) && priorRun!.RunType != runType)
        {
            throw new InvalidOperationException(
                $"Strategy '{strategyId}' must retain its approved {priorRun.RunType} execution mode during recovery. " +
                "Use the promotion workflow to approve a different run type.");
        }

        if ((resumesPausedRun || recoveryAttempt) &&
            await ReadRetirementRefusalAsync(priorRun!, ct).ConfigureAwait(false) is { } retired)
        {
            // Retirement is permanent: resuming or recovering the run would trade it again.
            throw new InvalidOperationException($"Strategy '{strategyId}' run '{priorRun!.RunId}' {retired}");
        }

        if (resumesPausedRun || recoveryAttempt)
        {
            await ValidateLiveRecoveryApprovalAsync(priorRun!, ct).ConfigureAwait(false);
        }

        StrategyRunEntry requested;
        if (priorRun?.LastLifecycleEvent == StrategyRunLifecycleEventType.StartRequested)
        {
            if (priorRun.RunType != runType)
            {
                throw new InvalidOperationException(
                    $"Strategy '{strategyId}' already has a retained {priorRun.RunType} start intent. " +
                    "Reconcile or complete that intent before requesting a different run type.");
            }

            requested = priorRun;
        }
        else if (resumesPausedRun)
        {
            requested = StrategyLifecycleFactMapping.Attach(
                priorRun!.RequestStart(LifecycleActorId, "Strategy session resume requested."),
                StrategyRunLifecycleEventType.StartRequested, startTransition);
            await _repository.RecordLifecycleEventAsync(
                requested, StrategyRunLifecycleEventType.StartRequested, ct).ConfigureAwait(false);
            UpdateCurrentRun(strategyId, strategy, requested);
        }
        else
        {
            StrategyRunEntry? recovery = null;
            if (recoveryAttempt)
            {
                recovery = priorRun!.LastLifecycleEvent == StrategyRunLifecycleEventType.RecoveryAttempted
                    ? priorRun
                    : priorRun.RecoveryAttempted(
                        priorRun.RunId,
                        priorRun.AttemptNumber + 1,
                        LifecycleActorId,
                        $"Restart requested while strategy was {strategy.Status}.");
                if (priorRun.LastLifecycleEvent != StrategyRunLifecycleEventType.RecoveryAttempted)
                {
                    await _repository.RecordLifecycleEventAsync(
                        recovery,
                        StrategyRunLifecycleEventType.RecoveryAttempted,
                        ct).ConfigureAwait(false);
                    UpdateCurrentRun(strategyId, strategy, recovery);
                }
            }

            var run = recovery is null
                ? StrategyRunEntry.Start(strategyId, strategy.Name, runType)
                : CreateRecoveryRun(recovery);
            requested = StrategyLifecycleFactMapping.Attach(
                run.RequestStart(
                    LifecycleActorId,
                    recoveryAttempt ? "Strategy recovery start requested." : "Strategy start requested."),
                StrategyRunLifecycleEventType.StartRequested, startTransition);
            await _repository.RecordLifecycleEventAsync(
                requested,
                StrategyRunLifecycleEventType.StartRequested,
                ct).ConfigureAwait(false);
            UpdateCurrentRun(strategyId, strategy, requested);
        }

        _logger.LogInformation(
            "Starting strategy {StrategyId} (run {RunId}, mode {RunType})",
            strategyId,
            requested.RunId,
            runType);

        try
        {
            await strategy.StartAsync(ctx, ct).ConfigureAwait(false);
            RequireExternalStatus(strategy, StrategyStatus.Running, "start");
        }
        catch (OperationCanceledException exception)
        {
            var cancelled = requested.Cancel(exception, "Strategy start was cancelled.") with
            {
                ActorId = LifecycleActorId
            };
            return await PersistTerminalAndUpdateAsync(
                strategyId,
                strategy,
                cancelled,
                StrategyRunLifecycleEventType.Cancelled,
                exception).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var failed = requested.StartFailed(exception) with { ActorId = LifecycleActorId };
            return await PersistTerminalAndUpdateAsync(
                strategyId,
                strategy,
                failed,
                StrategyRunLifecycleEventType.StartFailed,
                exception).ConfigureAwait(false);
        }

        var started = resumesPausedRun
            ? requested.Resumed(LifecycleActorId, "Paused strategy resumed externally.")
            : requested.RecoveryParentRunId is not null
                ? requested.Recovered(LifecycleActorId, "Strategy recovery started externally.")
                : requested.Started(LifecycleActorId, "Strategy started externally.");
        started = StrategyLifecycleFactMapping.Attach(
            started with { TerminalStatus = null }, started.LastLifecycleEvent,
            startTransition.NextState == nameof(StrategyStatus.WarmingUp)
                ? [startTransition, StrategyLifecycleInterop.EvaluateWarmupCompleted(nameof(StrategyStatus.WarmingUp))]
                : [startTransition]);
        return await PersistExternallyCompletedAsync(
            strategyId,
            strategy,
            started,
            started.LastLifecycleEvent,
            "The strategy started externally, but its final start evidence could not be retained.",
            ct).ConfigureAwait(false);
    }

    /// <summary>Pauses a running strategy and returns its retained terminal operation receipt.</summary>
    public Task<VerifiedOperationOutcome> PauseAsync(
        string strategyId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(strategyId);
        return ExecuteSerializedAsync(
            strategyId,
            ct,
            token => WithSessionControlAsync(strategyId, token,
                sessionToken => PauseCoreAsync(strategyId, sessionToken)));
    }

    /// <summary>
    /// Pauses <paramref name="strategyId"/> only while <paramref name="runId"/> is the run it holds
    /// and is running, retaining <paramref name="reason"/> on the pause. Returns null and pauses
    /// nothing when the strategy is not registered, holds another run, or is not running, so a
    /// caller acting on one run never pauses a different run of the same strategy. The check and
    /// the pause run under the same per-strategy command gate as every other lifecycle command.
    /// </summary>
    public Task<VerifiedOperationOutcome?> PauseRunAsync(
        string strategyId,
        string runId,
        string reason,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(strategyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return ExecuteSerializedAsync<VerifiedOperationOutcome?>(
            strategyId,
            ct,
            token => WithSessionControlAsync<VerifiedOperationOutcome?>(strategyId, token, async sessionToken =>
            {
                ILiveStrategy? strategy;
                lock (_lock)
                {
                    strategy = _registered.TryGetValue(strategyId, out var registered) ? registered.Strategy : null;
                }

                if (strategy is null || strategy.Status != StrategyStatus.Running)
                {
                    return null;
                }

                var (_, currentRun) = await GetRegisteredEntryWithHistoryAsync(strategyId, sessionToken)
                    .ConfigureAwait(false);
                string? sessionRunId;
                lock (_lock)
                {
                    sessionRunId = _sessions.TryGetValue(strategyId, out var session) ? session.RunId : null;
                }

                if (!string.Equals(currentRun?.RunId, runId, StringComparison.Ordinal) ||
                    (sessionRunId is not null && !string.Equals(sessionRunId, runId, StringComparison.Ordinal)))
                {
                    _logger.LogWarning(
                        "Run-scoped pause of strategy {StrategyId} refused: run {RunId} is not the run it holds ({CurrentRunId})",
                        strategyId, runId, currentRun?.RunId);
                    return null;
                }

                return await PauseCoreAsync(strategyId, sessionToken, reason.Trim()).ConfigureAwait(false);
            }));
    }

    private async Task<VerifiedOperationOutcome> PauseCoreAsync(
        string strategyId,
        CancellationToken ct,
        string? reason = null)
    {
        var (strategy, currentRun) = await GetRegisteredEntryWithHistoryAsync(strategyId, ct)
            .ConfigureAwait(false);
        var pauseTransition = StrategyLifecycleInterop.EvaluatePause(
            strategy.Status.ToString(), strategy.FaultReason ?? string.Empty);
        if (!pauseTransition.IsValid)
        {
            throw new InvalidOperationException(pauseTransition.Reason);
        }

        if (currentRun is null)
        {
            throw new InvalidOperationException(
                $"Strategy '{strategyId}' cannot be paused without a retained current run.");
        }

        var requested = currentRun.LastLifecycleEvent == StrategyRunLifecycleEventType.PauseRequested
            ? currentRun
            : currentRun.PauseRequested(LifecycleActorId, reason);
        if (currentRun.LastLifecycleEvent != StrategyRunLifecycleEventType.PauseRequested)
        {
            await _repository.RecordLifecycleEventAsync(
                requested,
                StrategyRunLifecycleEventType.PauseRequested,
                ct).ConfigureAwait(false);
            UpdateCurrentRun(strategyId, strategy, requested);
        }

        _logger.LogInformation("Pausing strategy {StrategyId}", strategyId);
        try
        {
            await strategy.PauseAsync(ct).ConfigureAwait(false);
            RequireExternalStatus(strategy, StrategyStatus.Paused, "pause");
        }
        catch (OperationCanceledException exception)
        {
            var cancelled = requested.Cancel(exception, "Strategy pause was cancelled.") with
            {
                ActorId = LifecycleActorId
            };
            return await PersistTerminalAndUpdateAsync(
                strategyId,
                strategy,
                cancelled,
                StrategyRunLifecycleEventType.Cancelled,
                exception).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var failed = requested.PauseFailed(exception, LifecycleActorId);
            return await PersistTerminalAndUpdateAsync(
                strategyId,
                strategy,
                failed,
                StrategyRunLifecycleEventType.PauseFailed,
                exception).ConfigureAwait(false);
        }

        var paused = StrategyLifecycleFactMapping.Attach(
            requested.Paused(LifecycleActorId, reason ?? "Strategy paused externally."),
            StrategyRunLifecycleEventType.Paused, pauseTransition) with
        {
            TerminalStatus = StrategyRunStatus.Paused
        };
        return await PersistExternallyCompletedAsync(
            strategyId,
            strategy,
            paused,
            StrategyRunLifecycleEventType.Paused,
            "The strategy paused externally, but its final pause evidence could not be retained.",
            ct).ConfigureAwait(false);
    }

    /// <summary>Stops a strategy and returns its retained terminal operation receipt.</summary>
    public Task<VerifiedOperationOutcome> StopAsync(
        string strategyId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(strategyId);
        return ExecuteSerializedAsync(
            strategyId,
            ct,
            token => StopCoreAsync(strategyId, token));
    }

    /// <summary>
    /// Stops <paramref name="strategyId"/> only while <paramref name="runId"/> is the run it holds:
    /// its current run and, when an engine session is bound, the session's run. Returns null and
    /// stops nothing when the strategy is not registered or holds another run, so a caller acting
    /// on one run never halts a different run of the same strategy. The check and the stop run
    /// under the same per-strategy command gate as every other lifecycle command.
    /// </summary>
    public Task<VerifiedOperationOutcome?> StopRunAsync(
        string strategyId,
        string runId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(strategyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        return ExecuteSerializedAsync<VerifiedOperationOutcome?>(
            strategyId,
            ct,
            async token =>
            {
                lock (_lock)
                {
                    if (!_registered.ContainsKey(strategyId))
                    {
                        return null;
                    }
                }

                var (_, currentRun) = await GetRegisteredEntryWithHistoryAsync(strategyId, token)
                    .ConfigureAwait(false);
                string? sessionRunId;
                lock (_lock)
                {
                    sessionRunId = _sessions.TryGetValue(strategyId, out var session) ? session.RunId : null;
                }

                if (!string.Equals(currentRun?.RunId, runId, StringComparison.Ordinal) ||
                    (sessionRunId is not null && !string.Equals(sessionRunId, runId, StringComparison.Ordinal)))
                {
                    _logger.LogWarning(
                        "Run-scoped stop of strategy {StrategyId} refused: run {RunId} is not the run it holds ({CurrentRunId})",
                        strategyId, runId, currentRun?.RunId);
                    return null;
                }

                return await StopCoreAsync(strategyId, token).ConfigureAwait(false);
            });
    }

    private async Task<VerifiedOperationOutcome> StopCoreAsync(
        string strategyId,
        CancellationToken ct)
    {
        var (strategy, currentRun) = await GetRegisteredEntryWithHistoryAsync(strategyId, ct)
            .ConfigureAwait(false);
        Func<CancellationToken, Task<VerifiedOperationOutcome>>? stopSession;
        bool sessionActive;
        lock (_lock)
        {
            stopSession = _sessions.TryGetValue(strategyId, out var session) ? session.Stop : null;
            sessionActive = session?.Active == true;
        }

        var preserveSessionFailure = stopSession is not null && currentRun?.TerminalStatus == StrategyRunStatus.Failed;

        if (stopSession is not null && currentRun is not null && (sessionActive || currentRun.EndedAt is null))
        {
            // The session owns stop intent as well as cleanup and metrics. A manager append
            // here could race activation or host suspension before completion is admitted.
            return await StopSessionAndUpdateAsync(strategyId, strategy, currentRun.RunId, stopSession, ct)
                .ConfigureAwait(false);
        }

        if (stopSession is not null && currentRun?.EndedAt is not null)
        {
            if (sessionActive || strategy.Status != StrategyStatus.Faulted)
            {
                return StrategyRunStore.RequireTerminalOutcome(currentRun, currentRun.LastLifecycleEvent);
            }

            // Retry only failed external cleanup after the session has retired. Its fills,
            // metrics and OnFinished callback have already been finalized for this attempt.
            stopSession = null;
        }

        var stopTransition = StrategyLifecycleInterop.EvaluateStop(
            strategy.Status.ToString(), strategy.FaultReason ?? string.Empty);
        if (!stopTransition.IsValid)
        {
            if (stopSession is not null && currentRun is not null)
            {
                // Startup or natural shutdown may already be in flight. The owning session
                // serializes cleanup and supplies the outcome for this exact run.
                return await StopSessionAndUpdateAsync(strategyId, strategy, currentRun.RunId, stopSession, ct)
                    .ConfigureAwait(false);
            }

            throw new InvalidOperationException(stopTransition.Reason);
        }

        if (currentRun is null)
        {
            throw new InvalidOperationException(
                $"Strategy '{strategyId}' cannot be stopped without a retained current run.");
        }

        _logger.LogInformation("Stopping strategy {StrategyId}", strategyId);
        var requested = currentRun.LastLifecycleEvent == StrategyRunLifecycleEventType.StopRequested
            ? currentRun
            : StrategyLifecycleFactMapping.Attach(currentRun.RequestStop(LifecycleActorId),
                StrategyRunLifecycleEventType.StopRequested, stopTransition);
        if (currentRun.LastLifecycleEvent != StrategyRunLifecycleEventType.StopRequested)
        {
            try
            {
                await _repository.RecordLifecycleEventAsync(
                    requested,
                    StrategyRunLifecycleEventType.StopRequested,
                    ct).ConfigureAwait(false);
            }
            catch (Exception) when (stopSession is not null && !ct.IsCancellationRequested)
            {
                var latest = await _repository.GetRunByIdAsync(currentRun.RunId, ct).ConfigureAwait(false);
                if (latest is null || latest.EndedAt is null &&
                    latest.LastLifecycleEvent != StrategyRunLifecycleEventType.StopRequested)
                {
                    throw;
                }

                return await StopSessionAndUpdateAsync(strategyId, strategy, currentRun.RunId, stopSession, ct)
                    .ConfigureAwait(false);
            }

            UpdateCurrentRun(strategyId, strategy, requested);
        }

        if (stopSession is not null)
        {
            // The engine owns cleanup, delivery draining, metrics, and terminal persistence.
            // Cancellation only stops waiting; it must not abandon admitted shutdown work.
            return await StopSessionAndUpdateAsync(strategyId, strategy, requested.RunId, stopSession, ct)
                .ConfigureAwait(false);
        }

        try
        {
            await strategy.StopAsync(ct).ConfigureAwait(false);
            RequireExternalStatus(strategy, StrategyStatus.Stopped, "stop");
        }
        catch (OperationCanceledException exception)
        {
            if (preserveSessionFailure)
            {
                var failed = requested.StopFailed(new AggregateException(
                    "The session failed and its cleanup retry was cancelled.",
                    new InvalidOperationException(requested.ExceptionMessage ?? requested.Reason), exception),
                    LifecycleActorId);
                return await PersistTerminalAndUpdateAsync(
                    strategyId, strategy, failed, StrategyRunLifecycleEventType.StopFailed,
                    exception).ConfigureAwait(false);
            }

            var cancelled = requested.Cancel(exception, "Strategy stop was cancelled.") with
            {
                ActorId = LifecycleActorId
            };
            cancelled = cancelled with { EndedAt = requested.EndedAt ?? cancelled.EndedAt };
            return await PersistTerminalAndUpdateAsync(
                strategyId,
                strategy,
                cancelled,
                StrategyRunLifecycleEventType.Cancelled,
                exception).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var failure = preserveSessionFailure
                ? new AggregateException("The session and its cleanup retry failed.",
                    new InvalidOperationException(requested.ExceptionMessage ?? requested.Reason), exception)
                : exception;
            var failed = requested.StopFailed(failure, LifecycleActorId);
            return await PersistTerminalAndUpdateAsync(
                strategyId,
                strategy,
                failed,
                StrategyRunLifecycleEventType.StopFailed,
                exception).ConfigureAwait(false);
        }

        if (preserveSessionFailure)
        {
            var retainedFailure = requested with
            {
                LastLifecycleEvent = StrategyRunLifecycleEventType.Failed,
                LifecycleEventAtUtc = DateTimeOffset.UtcNow,
                ActorId = LifecycleActorId,
                Reason = "External cleanup succeeded on retry; the original session attempt remains failed."
            };
            return await PersistTerminalAndUpdateAsync(
                strategyId, strategy, retainedFailure, StrategyRunLifecycleEventType.Failed,
                operationException: null, CancellationToken.None).ConfigureAwait(false);
        }

        var completed = StrategyLifecycleFactMapping.Attach(
            requested.Complete(requested.Metrics), StrategyRunLifecycleEventType.Completed,
            StrategyLifecycleInterop.EvaluateStopCompleted(nameof(StrategyStatus.Stopping))) with
        {
            ActorId = LifecycleActorId,
            TerminalStatus = StrategyRunStatus.Stopped
        };
        completed = completed with { EndedAt = requested.EndedAt ?? completed.EndedAt };
        return await PersistExternallyCompletedAsync(
            strategyId,
            strategy,
            completed,
            StrategyRunLifecycleEventType.Completed,
            "The strategy stopped externally, but its final completion evidence could not be retained.",
            ct).ConfigureAwait(false);
    }

    private async Task<VerifiedOperationOutcome> StopSessionAndUpdateAsync(
        string strategyId,
        ILiveStrategy strategy,
        string runId,
        Func<CancellationToken, Task<VerifiedOperationOutcome>> stopSession,
        CancellationToken ct)
    {
        var outcome = await stopSession(ct).ConfigureAwait(false);
        VerifiedOperationOutcomeValidator.ValidateAndThrow(outcome);
        var retained = await _repository.GetRunByIdAsync(runId, CancellationToken.None).ConfigureAwait(false);
        if (retained is not null)
        {
            UpdateCurrentRun(strategyId, strategy, retained);
        }

        return outcome;
    }

    /// <summary>
    /// Reconciles retained history with an external strategy state after an earlier final-evidence
    /// append failed. The external action is not repeated.
    /// </summary>
    public Task<VerifiedOperationOutcome> ReconcileExternalStateAsync(
        string strategyId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(strategyId);
        return ExecuteSerializedAsync(
            strategyId,
            ct,
            token => ReconcileExternalStateCoreAsync(strategyId, token));
    }

    private async Task<VerifiedOperationOutcome> ReconcileExternalStateCoreAsync(
        string strategyId,
        CancellationToken ct)
    {
        var (strategy, currentRun) = await GetRegisteredEntryWithHistoryAsync(strategyId, ct)
            .ConfigureAwait(false);
        if (currentRun is null)
        {
            throw new InvalidOperationException(
                $"Strategy '{strategyId}' has no retained run to reconcile.");
        }

        if (currentRun.LastLifecycleEvent == StrategyRunLifecycleEventType.EvidencePersistenceFailed &&
            currentRun.TerminalStatus is StrategyRunStatus.Failed or StrategyRunStatus.Cancelled)
        {
            // An observed external state can confirm an action, but cannot repair failed
            // session callbacks, lost fills, or cancellation retained in that attempt.
            return StrategyRunStore.RequireTerminalOutcome(currentRun, currentRun.LastLifecycleEvent);
        }

        StrategyRunEntry reconciled;
        StrategyRunLifecycleEventType eventType;
        switch (strategy.Status)
        {
            case StrategyStatus.Running when currentRun.LastLifecycleEvent is
                StrategyRunLifecycleEventType.StartRequested or
                StrategyRunLifecycleEventType.StartFailed or
                StrategyRunLifecycleEventType.EvidencePersistenceFailed:
                var running = currentRun.TerminalStatus == StrategyRunStatus.Paused
                    ? currentRun.Resumed(LifecycleActorId, "Reconciled externally resumed strategy state.")
                    : currentRun.RecoveryParentRunId is not null
                        ? currentRun.Recovered(LifecycleActorId, "Reconciled externally recovered strategy state.")
                        : currentRun.Started(LifecycleActorId, "Reconciled externally running strategy state.");
                reconciled = running with
                {
                    EndedAt = null,
                    TerminalStatus = null
                };
                eventType = reconciled.LastLifecycleEvent;
                break;
            case StrategyStatus.Paused when currentRun.LastLifecycleEvent is
                StrategyRunLifecycleEventType.PauseRequested or
                StrategyRunLifecycleEventType.PauseFailed or
                StrategyRunLifecycleEventType.EvidencePersistenceFailed:
                reconciled = currentRun.Paused(
                    LifecycleActorId,
                    "Reconciled externally paused strategy state.") with
                {
                    TerminalStatus = StrategyRunStatus.Paused
                };
                eventType = StrategyRunLifecycleEventType.Paused;
                break;
            case StrategyStatus.Stopped when currentRun.LastLifecycleEvent is
                StrategyRunLifecycleEventType.StopRequested or
                StrategyRunLifecycleEventType.StopFailed or
                StrategyRunLifecycleEventType.EvidencePersistenceFailed:
                var now = DateTimeOffset.UtcNow;
                reconciled = currentRun with
                {
                    EndedAt = currentRun.EndedAt ?? now,
                    TerminalStatus = StrategyRunStatus.Stopped,
                    LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
                    LifecycleEventAtUtc = now,
                    ActorId = LifecycleActorId,
                    Reason = "Reconciled externally stopped strategy state.",
                    ExceptionType = null,
                    ExceptionMessage = null,
                    ExceptionStackTrace = null
                };
                eventType = StrategyRunLifecycleEventType.Completed;
                break;
            case StrategyStatus.Running when currentRun.LastLifecycleEvent is
                StrategyRunLifecycleEventType.Started or
                StrategyRunLifecycleEventType.Activated or
                StrategyRunLifecycleEventType.Resumed or
                StrategyRunLifecycleEventType.Recovered:
            case StrategyStatus.Paused when currentRun.LastLifecycleEvent == StrategyRunLifecycleEventType.Paused:
            case StrategyStatus.Stopped when currentRun.LastLifecycleEvent == StrategyRunLifecycleEventType.Completed:
                return StrategyRunStore.RequireTerminalOutcome(currentRun, currentRun.LastLifecycleEvent);
            default:
                throw new InvalidOperationException(
                    $"Strategy '{strategyId}' external state '{strategy.Status}' cannot be reconciled from " +
                    $"retained event '{currentRun.LastLifecycleEvent}'.");
        }

        reconciled = StrategyLifecycleFactMapping.Attach(reconciled, eventType, eventType switch
        {
            StrategyRunLifecycleEventType.Started or StrategyRunLifecycleEventType.Activated or StrategyRunLifecycleEventType.Recovered =>
                StrategyLifecycleInterop.EvaluateWarmupCompleted(nameof(StrategyStatus.WarmingUp)),
            StrategyRunLifecycleEventType.Resumed =>
                StrategyLifecycleInterop.EvaluateStart(nameof(StrategyStatus.Paused)),
            StrategyRunLifecycleEventType.Paused =>
                StrategyLifecycleInterop.EvaluatePause(nameof(StrategyStatus.Running)),
            StrategyRunLifecycleEventType.Completed =>
                StrategyLifecycleInterop.EvaluateStopCompleted(nameof(StrategyStatus.Stopping)),
            _ => throw new InvalidOperationException("Unsupported lifecycle reconciliation outcome.")
        });

        return await PersistTerminalAndUpdateAsync(
            strategyId,
            strategy,
            reconciled,
            eventType,
            operationException: null,
            ct).ConfigureAwait(false);
    }

    /// <summary>Returns a snapshot of all registered strategy IDs and their current status.</summary>
    public IReadOnlyDictionary<string, StrategyStatus> GetStatuses()
    {
        lock (_lock)
        {
            return _registered.ToDictionary(
                static pair => pair.Key,
                static pair => pair.Value.Strategy.Status);
        }
    }

    /// <summary>
    /// Reads what a lifecycle command would act on, without taking the command gate and without
    /// changing anything. Null when the strategy is not registered.
    /// </summary>
    public StrategyControlSnapshot? GetControlSnapshot(string strategyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(strategyId);
        lock (_lock)
        {
            if (!_registered.TryGetValue(strategyId, out var entry))
            {
                return null;
            }

            _sessions.TryGetValue(strategyId, out var session);
            return new StrategyControlSnapshot(
                strategyId,
                entry.Strategy.Status,
                entry.Strategy.FaultReason,
                entry.CurrentRun,
                session?.RunId,
                session?.Active == true);
        }
    }

    /// <summary>
    /// As <see cref="GetControlSnapshot"/>, with the run read from the repository the way a
    /// command reads it. An engine session records a run's end in the repository, so the
    /// registration alone can still show an ended run as open.
    /// </summary>
    public async Task<StrategyControlSnapshot?> GetControlSnapshotAsync(
        string strategyId,
        CancellationToken ct = default)
    {
        if (GetControlSnapshot(strategyId) is not { } snapshot)
        {
            return null;
        }

        var retained = snapshot.CurrentRun is { } bound
            ? await _repository.GetRunByIdAsync(bound.RunId, ct).ConfigureAwait(false)
            : await _repository.GetLatestRunAsync(strategyId, ct).ConfigureAwait(false);
        return retained is null || !ShouldUseRetainedRun(snapshot.CurrentRun, retained)
            ? snapshot
            : snapshot with { CurrentRun = retained };
    }

    private async Task<T> ExecuteSerializedAsync<T>(
        string strategyId,
        CancellationToken ct,
        Func<CancellationToken, Task<T>> operation)
    {
        var commandGate = _commandGates.GetOrAdd(
            strategyId,
            static _ => new SemaphoreSlim(1, 1));
        await commandGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await operation(ct).ConfigureAwait(false);
        }
        finally
        {
            commandGate.Release();
        }
    }

    private async Task<T> WithSessionControlAsync<T>(
        string strategyId,
        CancellationToken ct,
        Func<CancellationToken, Task<T>> operation,
        bool requireAdmission = true)
    {
        SessionBinding? session;
        lock (_lock)
        {
            _sessions.TryGetValue(strategyId, out session);
        }
        var controlGate = session?.ControlGate;
        if (controlGate is null)
        {
            if (requireAdmission && session?.CanControl?.Invoke() == false)
                throw new InvalidOperationException("The live session no longer accepts start or pause commands.");
            return await operation(ct).ConfigureAwait(false);
        }

        // All manager commands take the strategy gate before this run gate. Engine resume
        // uses this same order, so a manager stop never waits behind a resume awaiting it.
        await controlGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (requireAdmission && session?.CanControl?.Invoke() == false)
                throw new InvalidOperationException("The live session no longer accepts start or pause commands.");
            return await operation(ct).ConfigureAwait(false);
        }
        finally
        {
            controlGate.Release();
        }
    }

    private sealed record SessionBinding(
        string RunId,
        Func<CancellationToken, Task<VerifiedOperationOutcome>> Stop,
        bool Active,
        SemaphoreSlim? ControlGate,
        Func<bool>? CanControl,
        PaperFillPricing? PaperFillPricing);

    private async Task<(ILiveStrategy Strategy, StrategyRunEntry? CurrentRun)>
        GetRegisteredEntryWithHistoryAsync(string strategyId, CancellationToken ct)
    {
        var registered = GetRegisteredEntry(strategyId);
        bool runBound;
        lock (_lock)
        {
            runBound = registered.CurrentRun is not null && _runBoundStrategies.TryGetValue(registered.Strategy, out _);
        }
        var retained = runBound
            ? await _repository.GetRunByIdAsync(registered.CurrentRun!.RunId, ct).ConfigureAwait(false)
            : await _repository.GetLatestRunAsync(strategyId, ct).ConfigureAwait(false);
        if (retained is null)
        {
            return registered;
        }

        lock (_lock)
        {
            if (!_registered.TryGetValue(strategyId, out var current))
            {
                throw new InvalidOperationException($"Strategy '{strategyId}' is not registered.");
            }

            if (runBound && (!ReferenceEquals(current.Strategy, registered.Strategy) ||
                             current.CurrentRun?.RunId != registered.CurrentRun!.RunId))
            {
                throw new InvalidOperationException(
                    $"Strategy '{strategyId}' registration changed while its retained run was being loaded.");
            }

            if (ShouldUseRetainedRun(current.CurrentRun, retained))
            {
                current = (current.Strategy, retained);
                _registered[strategyId] = current;
            }

            return current;
        }
    }

    private static bool ShouldUseRetainedRun(
        StrategyRunEntry? current,
        StrategyRunEntry retained)
    {
        if (current is null)
        {
            return true;
        }

        var currentUpdatedAt = current.LifecycleEventAtUtc ?? current.EndedAt ?? current.StartedAt;
        var retainedUpdatedAt = retained.LifecycleEventAtUtc ?? retained.EndedAt ?? retained.StartedAt;

        if (!string.Equals(current.RunId, retained.RunId, StringComparison.Ordinal))
        {
            // A repository projection may lag the command that just updated the in-memory run.
            // Never replace a newer run merely because the retained projection has another ID.
            return retainedUpdatedAt > currentUpdatedAt;
        }

        return retainedUpdatedAt >= currentUpdatedAt;
    }

    private (ILiveStrategy Strategy, StrategyRunEntry? CurrentRun) GetRegisteredEntry(string strategyId)
    {
        lock (_lock)
        {
            if (!_registered.TryGetValue(strategyId, out var entry))
            {
                throw new InvalidOperationException($"Strategy '{strategyId}' is not registered.");
            }

            return entry;
        }
    }

    private void UpdateCurrentRun(string strategyId, ILiveStrategy strategy, StrategyRunEntry run)
    {
        lock (_lock)
        {
            _registered[strategyId] = (strategy, run);
        }
    }

    private static StrategyRunEntry CreateRecoveryRun(StrategyRunEntry prior)
    {
        var attemptId = prior.AttemptId ?? throw new InvalidOperationException(
            $"Strategy '{prior.StrategyId}' recovery marker has no attempt identity.");
        var now = DateTimeOffset.UtcNow;

        // A restart executes the same approved inputs: keep the parameter, feed, engine,
        // portfolio/ledger/fund scope, realism, evidence and promotion-parent declarations.
        // Correlation identifies the original execution across attempts; recovery parent
        // identifies the immediate predecessor. Outcomes belong only to their producing run.
        var run = prior with
        {
            RunId = attemptId,
            StartedAt = now,
            EndedAt = null,
            Metrics = null,
            TerminalStatus = null,
            LastLifecycleEvent = StrategyRunLifecycleEventType.StartRequested,
            LifecycleEventAtUtc = now,
            CorrelationId = prior.CorrelationId ?? prior.RunId,
            ExceptionType = null,
            ExceptionMessage = null,
            ExceptionStackTrace = null,
            OutputMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
        };
        return run with
        {
            InputHashSha256 = StrategyRunEntry.ComputeBoundInputHash(run)
        };
    }

    /// <summary>
    /// Marks <paramref name="runId"/> as being retired until the handle is disposed: resuming or
    /// recovering it, or a run recovering it, is refused as if it were already retired. A
    /// retirement takes this before it stops the run and releases it once its post-mortem (the
    /// durable marker) is retained or the retirement is refused, so no recovery starts the run
    /// again in between.
    /// </summary>
    public IDisposable HoldRetirement(string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        _retiringRuns.AddOrUpdate(runId, 1, static (_, holds) => holds + 1);
        return new RetirementHold(this, runId);
    }

    private sealed class RetirementHold(StrategyLifecycleManager owner, string runId) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            while (owner._retiringRuns.TryGetValue(runId, out var holds))
            {
                if (holds <= 1
                        ? owner._retiringRuns.TryRemove(KeyValuePair.Create(runId, holds))
                        : owner._retiringRuns.TryUpdate(runId, holds - 1, holds))
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Why <paramref name="run"/> must not be resumed or recovered: a post-mortem (or a retirement
    /// in progress) marks it, the run it recovers, or its original run retired; or the retirement
    /// store holds a line that cannot be read, which may be that marker. Null when none applies.
    /// </summary>
    private async Task<string?> ReadRetirementRefusalAsync(StrategyRunEntry run, CancellationToken ct)
    {
        bool Marks(string? retiredRunId) => retiredRunId is not null &&
            (string.Equals(retiredRunId, run.RunId, StringComparison.Ordinal) ||
             (run.CorrelationId is { } original && string.Equals(retiredRunId, original, StringComparison.Ordinal)) ||
             (run.RecoveryParentRunId is { } parent && string.Equals(retiredRunId, parent, StringComparison.Ordinal)));

        const string retired = "was retired and cannot be resumed or recovered. Promote a new run to trade this strategy again.";
        if (_retiringRuns.Keys.Any(Marks))
        {
            return "is being retired and cannot be resumed or recovered.";
        }

        if (_retirements is null)
        {
            return null;
        }

        var load = await _retirements.LoadAsync(ct).ConfigureAwait(false);
        if (load.PostMortems.Any(postMortem => Marks(postMortem.RunId)))
        {
            return retired;
        }

        return load.UnreadableLines > 0
            ? "cannot be resumed or recovered. " + StrategyRetirementMarker.UnverifiableReason(load.UnreadableLines)
            : null;
    }

    private async Task ValidateLiveRecoveryApprovalAsync(StrategyRunEntry run, CancellationToken ct)
    {
        if (run.RunType != RunType.Live)
        {
            return;
        }

        if (_promotionRecordStore is null || _operatorControls is null)
        {
            throw new InvalidOperationException(
                "Live recovery requires the durable promotion authority and current execution controls.");
        }

        if (_brokerageConfiguration is not { LiveExecutionEnabled: true })
        {
            throw new InvalidOperationException("Live recovery requires enabled live brokerage routing.");
        }

        var originalRunId = run.CorrelationId ?? run.RunId;
        var decisions = await _promotionRecordStore.LoadAllAsync(ct).ConfigureAwait(false);
        var approval = decisions.FirstOrDefault(decision =>
            string.Equals(decision.TargetRunId, originalRunId, StringComparison.Ordinal) &&
            string.Equals(decision.SourceRunId, run.ParentRunId, StringComparison.Ordinal) &&
            string.Equals(decision.StrategyId, run.StrategyId, StringComparison.Ordinal) &&
            string.Equals(decision.AuditReference, run.AuditReference, StringComparison.Ordinal) &&
            decision.SourceRunType == RunType.Paper && decision.TargetRunType == RunType.Live);
        if (approval is null ||
            !string.Equals(approval.Decision, PromotionDecisionKinds.Approved, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(approval.ApprovedBy) ||
            PromotionApprovalChecklist.GetMissingRequiredItems(RunType.Live, approval.ApprovalChecklist).Length > 0)
        {
            throw new InvalidOperationException("Live recovery has no matching retained operator promotion approval.");
        }

        var approvedRun = await _repository.GetRunByIdAsync(originalRunId, ct).ConfigureAwait(false);
        if (approvedRun is null ||
            approvedRun.FundAccountId != run.FundAccountId ||
            !string.Equals(StrategyRunEntry.ComputeRealismBoundInputHash(approvedRun),
                StrategyRunEntry.ComputeRealismBoundInputHash(run), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Live recovery inputs differ from the approved execution configuration.");
        }

        var controlDecision = _operatorControls.EvaluateLivePromotion(
            approval.SourceRunId,
            run.StrategyId,
            approval.ManualOverrideId);
        if (!controlDecision.IsAllowed)
        {
            throw new InvalidOperationException(
                $"Live recovery approval is no longer valid: {controlDecision.RejectReason}");
        }

        var controls = _operatorControls.GetSnapshot();
        if (controls.ManualOverrides.Any(entry =>
                string.Equals(entry.Kind, ExecutionManualOverrideKinds.ForceBlockOrders, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(entry.StrategyId) ||
                 string.Equals(entry.StrategyId, run.StrategyId, StringComparison.OrdinalIgnoreCase)) &&
                (string.IsNullOrWhiteSpace(entry.RunId) ||
                 string.Equals(entry.RunId, approval.SourceRunId, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(entry.RunId, originalRunId, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(entry.RunId, run.RunId, StringComparison.OrdinalIgnoreCase))))
        {
            throw new InvalidOperationException("Live recovery is blocked by an active ForceBlockOrders override.");
        }
    }

    private async Task<VerifiedOperationOutcome> PersistExternallyCompletedAsync(
        string strategyId,
        ILiveStrategy strategy,
        StrategyRunEntry completed,
        StrategyRunLifecycleEventType eventType,
        string warningReason,
        CancellationToken ct)
    {
        try
        {
            return await PersistTerminalAndUpdateAsync(
                strategyId,
                strategy,
                completed,
                eventType,
                operationException: null,
                ct).ConfigureAwait(false);
        }
        catch (Exception persistenceException)
        {
            try
            {
                var retained = await _repository
                    .GetRunByIdAsync(completed.RunId, CancellationToken.None)
                    .ConfigureAwait(false);
                if (retained is not null && retained.LastLifecycleEvent == eventType)
                {
                    UpdateCurrentRun(strategyId, strategy, retained);
                    return StrategyRunStore.RequireTerminalOutcome(retained, eventType);
                }
            }
            catch (Exception verificationException)
            {
                _logger.LogWarning(
                    verificationException,
                    "Could not verify whether strategy lifecycle event {EventType} was retained for {StrategyId}",
                    eventType,
                    strategyId);
            }

            var warning = completed.EvidencePersistenceFailed(
                persistenceException,
                warningReason,
                LifecycleActorId);
            try
            {
                return await PersistTerminalAndUpdateAsync(
                    strategyId,
                    strategy,
                    warning,
                    StrategyRunLifecycleEventType.EvidencePersistenceFailed,
                    persistenceException,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception warningPersistenceException)
            {
                throw new InvalidOperationException(
                    $"Strategy '{strategyId}' completed its external lifecycle action, but neither its final " +
                    "transition nor recovery warning could be retained.",
                    new AggregateException(persistenceException, warningPersistenceException));
            }
        }
    }

    private async Task<VerifiedOperationOutcome> PersistTerminalAndUpdateAsync(
        string strategyId,
        ILiveStrategy strategy,
        StrategyRunEntry terminal,
        StrategyRunLifecycleEventType eventType,
        Exception? operationException,
        CancellationToken ct = default)
    {
        if (eventType is StrategyRunLifecycleEventType.StartFailed or StrategyRunLifecycleEventType.PauseFailed or
            StrategyRunLifecycleEventType.StopFailed or StrategyRunLifecycleEventType.Failed or StrategyRunLifecycleEventType.Cancelled)
        {
            terminal = StrategyLifecycleFactMapping.Attach(terminal, eventType,
                StrategyLifecycleInterop.EvaluateFail(strategy.Status.ToString(), strategy.FaultReason ?? string.Empty,
                    terminal.ExceptionMessage ?? terminal.Reason ?? "Strategy lifecycle action failed."));
        }

        try
        {
            var outcome = await _repository
                .RecordLifecycleEventWithOutcomeAsync(terminal, eventType, ct)
                .ConfigureAwait(false);
            if (outcome is null)
            {
                throw new InvalidOperationException(
                    $"Lifecycle event '{eventType}' did not produce a terminal operation receipt.");
            }

            VerifiedOperationOutcomeValidator.ValidateAndThrow(outcome);
            UpdateCurrentRun(strategyId, strategy, terminal with { LastLifecycleEvent = eventType });
            return outcome;
        }
        catch (Exception persistenceException) when (operationException is not null &&
                                                     !ReferenceEquals(operationException, persistenceException))
        {
            throw new InvalidOperationException(
                $"Strategy '{strategyId}' lifecycle action failed and its terminal evidence could not be retained.",
                new AggregateException(operationException, persistenceException));
        }
    }

    private static void RequireExternalStatus(
        ILiveStrategy strategy,
        StrategyStatus expectedStatus,
        string command)
    {
        var observedStatus = strategy.Status;
        if (observedStatus != expectedStatus)
        {
            throw new InvalidOperationException(
                $"Strategy '{strategy.StrategyId}' returned from {command} with state '{observedStatus}'; " +
                $"expected '{expectedStatus}'.");
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        string[] ids;
        lock (_lock)
        {
            ids = [.. _registered.Keys];
        }

        foreach (var id in ids)
        {
            try
            {
                var outcome = await StopAsync(id).ConfigureAwait(false);
                if (!outcome.IsSuccessful)
                {
                    _logger.LogWarning(
                        "Strategy {StrategyId} stop completed with terminal state {State} during dispose",
                        id,
                        outcome.State);
                }
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Error stopping strategy {StrategyId} during dispose", id);
            }
        }
    }
}

/// <summary>
/// The registration a lifecycle command would act on at one moment.
/// </summary>
/// <param name="CurrentRun">The run last bound to the registration; it may already have ended.</param>
/// <param name="SessionRunId">The run of the engine session bound to this strategy, when there is one.</param>
/// <param name="SessionActive">True while that session still executes.</param>
public sealed record StrategyControlSnapshot(
    string StrategyId,
    StrategyStatus Status,
    string? FaultReason,
    StrategyRunEntry? CurrentRun,
    string? SessionRunId,
    bool SessionActive);
