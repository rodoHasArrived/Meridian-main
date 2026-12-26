using System.Collections.Concurrent;
using System.Threading.Channels;
using Meridian.Execution;
using Meridian.Execution.Live;
using Meridian.Execution.Services;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Services;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Live.Designer;
using Microsoft.Extensions.Logging.Abstractions;
using ExecutionSdk = Meridian.Execution.Sdk;

namespace Meridian.Strategies.Live;

/// <summary>
/// Runs promoted paper/live strategy runs against the live market data feed. This is the live
/// counterpart of <c>BacktestEngine</c>: promotion approval (or the startup resume sweep) hands
/// a recorded <see cref="StrategyRunEntry"/> to <see cref="TryLaunchAsync"/>, which resolves the
/// concrete strategy from the catalog, subscribes the run's universe on the feed, drives the
/// strategy callbacks per event, and routes resulting orders through the governed
/// <see cref="IOrderManager"/> (OMS pre-trade gates included). Fills stream back from an OMS
/// delivery-or-accounted execution-report subscription into <c>OnOrderFill</c>, closing the
/// trading loop without allowing one slow run to block every other run.
/// </summary>
public sealed partial class LiveTradingEngine : IPromotedRunLauncher, IStrategyRunActivitySource, IStrategyIdleRunCloser, IAsyncDisposable
{
    private const string ActorId = "live-trading-engine";

    private readonly ILiveStrategyCatalog _catalog;
    private readonly ILiveMarketEventFeed _feed;
    private readonly ILiveFeedAdapter _feedAdapter;
    private readonly IOrderGateway _orderGateway;
    private readonly IOrderManager _orderManager;
    private readonly Meridian.Execution.Models.IPortfolioState _portfolioState;
    private readonly IStrategyRepository _repository;
    private readonly LiveTradingEngineOptions _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<LiveTradingEngine> _logger;
    private readonly StrategyLifecycleManager _lifecycleManager;
    private readonly ExecutionAuditTrailService? _auditTrail;
    private readonly BrokerageConfiguration? _brokerageConfiguration;
    private readonly DesignerPaperExecution? _designerPaper;
    private readonly Meridian.Storage.Ledger.ILedgerJournalLogFactory? _ledgerJournals;
    private readonly IStrategyDecisionTraceStore? _decisionTraces;
    private readonly IStrategyRunObservationStore? _observations;
    private readonly StrategyRunObservationSignal? _observationSignal;
    private readonly StrategyArtifactRegistry? _artifacts;
    private readonly StrategyLiveAuthorizationService? _liveAuthorizations;
    private readonly Func<PaperFillPricing?>? _paperFillPricing;
    private readonly CancellationTokenSource _engineCts = new();
    private readonly ConcurrentDictionary<string, ActiveRun> _activeRuns = new(StringComparer.Ordinal);
    // Authority-drift pauses in flight, one per run, so a burst of refused orders asks once.
    private readonly ConcurrentDictionary<string, Task> _authorityPauses = new(StringComparer.Ordinal);
    // Cross-strategy aggregation and the portfolio-aware risk rails read the registry, so
    // an active run's portfolio must appear under its real run id rather than only under
    // the host placeholder. Registering the shared host instance a second time is safe:
    // AggregatePortfolioService deduplicates by instance.
    private readonly Meridian.Execution.Services.PortfolioRegistry? _portfolioRegistry;
    private readonly IStrategyDecisionAgreementSource? _decisionAgreement;
    private readonly StrategyRunBudgetRegistry? _runBudgets;
    private readonly Lock _pumpLock = new();
    private readonly object _disposeSync = new();
    private Task? _reportPumpTask;
    private Task? _disposeTask;
    private TaskCompletionSource? _launchesDrained;
    private int _activeLaunches;
    private int _disposed;

    public LiveTradingEngine(
        ILiveStrategyCatalog catalog,
        ILiveMarketEventFeed feed,
        ILiveFeedAdapter feedAdapter,
        IOrderGateway orderGateway,
        IOrderManager orderManager,
        Meridian.Execution.Models.IPortfolioState portfolioState,
        IStrategyRepository repository,
        LiveTradingEngineOptions? options = null,
        ILoggerFactory? loggerFactory = null,
        StrategyLifecycleManager? lifecycleManager = null,
        ExecutionAuditTrailService? auditTrail = null,
        BrokerageConfiguration? brokerageConfiguration = null,
        Meridian.Execution.Services.PortfolioRegistry? portfolioRegistry = null,
        StrategyArtifactRegistry? artifacts = null,
        StrategyLiveAuthorizationService? liveAuthorizations = null,
        DesignerPaperExecution? designerPaper = null,
        Meridian.Storage.Ledger.ILedgerJournalLogFactory? ledgerJournals = null,
        Func<PaperFillPricing?>? paperFillPricing = null,
        IStrategyDecisionTraceStore? decisionTraces = null,
        IStrategyRunObservationStore? observations = null,
        StrategyRunObservationSignal? observationSignal = null,
        IStrategyDecisionAgreementSource? decisionAgreement = null,
        StrategyRunBudgetRegistry? runBudgets = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _feed = feed ?? throw new ArgumentNullException(nameof(feed));
        _feedAdapter = feedAdapter ?? throw new ArgumentNullException(nameof(feedAdapter));
        _orderGateway = orderGateway ?? throw new ArgumentNullException(nameof(orderGateway));
        _orderManager = orderManager ?? throw new ArgumentNullException(nameof(orderManager));
        _portfolioState = portfolioState ?? throw new ArgumentNullException(nameof(portfolioState));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _options = options ?? new LiveTradingEngineOptions();
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<LiveTradingEngine>();
        _lifecycleManager = lifecycleManager ?? new StrategyLifecycleManager(
            repository, _loggerFactory.CreateLogger<StrategyLifecycleManager>());
        _auditTrail = auditTrail;
        _brokerageConfiguration = brokerageConfiguration;
        _portfolioRegistry = portfolioRegistry;
        _designerPaper = designerPaper;
        _ledgerJournals = ledgerJournals;
        _decisionTraces = decisionTraces;
        _observations = observations;
        _observationSignal = observationSignal;
        _artifacts = artifacts;
        _liveAuthorizations = liveAuthorizations;
        _paperFillPricing = paperFillPricing;
        _decisionAgreement = decisionAgreement;
        _runBudgets = runBudgets;
        // A live run whose grant expired or no longer matches its artifact is paused, not left
        // running with every order refused.
        liveAuthorizations?.AttachAuthorityDriftHandler(RequestAuthorityPause);
    }

    /// <summary>
    /// Schedules a lifecycle pause of an owned live run whose live authority has drifted, with the
    /// drift retained as the pause reason. Never waits: it is called under the run's authority lock
    /// on the order path, and the pause takes the run's lifecycle gates. Already paused, stopping,
    /// or not owned here: nothing to do.
    /// </summary>
    private void RequestAuthorityPause(string runId, string reason)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            !_activeRuns.TryGetValue(runId, out var activeRun) ||
            activeRun.Session.RunType != RunType.Live || activeRun.Session.IsPaused || activeRun.Stopping)
            return;

        CancellationToken engineToken;
        try
        {
            engineToken = _engineCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_authorityPauses.TryAdd(runId, pending.Task))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                var outcome = await _lifecycleManager.PauseRunAsync(
                    activeRun.Session.StrategyId, runId, $"Live authority drift: {reason}", engineToken).ConfigureAwait(false);
                if (outcome is null)
                    _logger.LogInformation("Live run {RunId} was not paused for authority drift: it is no longer running here.", runId);
                else
                    _logger.LogWarning(
                        "Authority-drift pause of live run {RunId} finished {Outcome}: {Reason}", runId, outcome.State, reason);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !engineToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Live run {RunId} could not be paused for authority drift; its orders stay refused.", runId);
            }
            catch (OperationCanceledException)
            {
                // Engine shutdown: the run is suspended with every other run.
            }
            finally
            {
                _authorityPauses.TryRemove(runId, out _);
                pending.TrySetResult();
            }
        }, CancellationToken.None);
    }

    /// <summary>Run ids owned by this engine, including restored paused runs.</summary>
    public IReadOnlyCollection<string> ActiveRunIds => _activeRuns.Keys.ToArray();

    /// <inheritdoc/>
    public StrategyRunActivity? ReadActivity(string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        return _activeRuns.TryGetValue(runId, out var active) ? active.Session.ReadActivity() : null;
    }

    /// <summary>Owned runs awaiting explicit operator resume.</summary>
    public IReadOnlyCollection<string> PausedRunIds => _activeRuns
        .Where(static pair => pair.Value.Session.IsPaused)
        .Select(static pair => pair.Key).ToArray();

    /// <inheritdoc/>
    public async Task<RunLaunchResult> TryLaunchAsync(StrategyRunEntry run, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(run);

        var launchLease = TryEnterLaunch();
        if (launchLease is null)
        {
            return RunLaunchResult.Deferred("The live trading engine is shutting down.");
        }

        using (launchLease)
        {
            if (!_options.Enabled)
            {
                return await DeferAsync(run, "The live trading engine is disabled on this host.", ct).ConfigureAwait(false);
            }

            if (run.RunType is not (RunType.Paper or RunType.Live))
            {
                return RunLaunchResult.Deferred($"Run type {run.RunType} is not executable on the live trading engine.");
            }

            if (run.EndedAt.HasValue)
            {
                return RunLaunchResult.Deferred("Run has already ended.");
            }

            if (!HasOpenControlStatus(run))
            {
                return RunLaunchResult.Deferred("Run has a terminal outcome and cannot be activated.");
            }

            if (run.RunType == RunType.Live)
            {
                if (!_options.AllowLiveRuns)
                {
                    return await DeferAsync(
                        run,
                        $"Live runs are disabled ({LiveTradingEngineOptions.SectionKey}:AllowLiveRuns is false); the run stays retained until live execution is enabled.",
                        ct).ConfigureAwait(false);
                }

                if (_brokerageConfiguration is not { LiveExecutionEnabled: true })
                {
                    return await DeferAsync(
                        run,
                        "Live runs require BrokerageConfiguration.LiveExecutionEnabled; the run stays retained until brokerage routing is enabled.",
                        ct).ConfigureAwait(false);
                }

                if (run.FundAccountId is null || run.FundAccountId == Guid.Empty)
                {
                    return await DeferAsync(
                        run,
                        "Live runs require a retained fund account for account-scoped broker readiness.",
                        ct).ConfigureAwait(false);
                }
            }

            if (run.RunType == RunType.Live && await CheckLiveAuthorizationAsync(run, ct).ConfigureAwait(false) is { } authorizationBlock)
                return await DeferAsync(run, authorizationBlock, ct).ConfigureAwait(false);

            if (_activeRuns.ContainsKey(run.RunId))
            {
                return RunLaunchResult.Success();
            }

            if (_activeRuns.Values.Any(active => active.Session.StrategyId == run.StrategyId))
            {
                return await DeferAsync(run,
                    "This strategy already has an active run. Stop it before launching another parameter set or execution mode.",
                    ct).ConfigureAwait(false);
            }

            StrategyArtifact? artifact = null;
            var creationParameters = run.ParameterSet;
            if (run.StrategyArtifactId is { } artifactId)
            {
                try
                {
                    artifact = _artifacts is null ? null : await _artifacts.GetAsync(artifactId, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not verify artifact for run {RunId}.", run.RunId);
                }
                if (artifact is null || artifact.StrategyId != run.StrategyId)
                    return await DeferAsync(run, "The exact retained strategy artifact could not be verified.", ct).ConfigureAwait(false);
                if (artifact.Route == StrategyAuthoringRoute.ComposedResearch)
                    return await DeferAsync(run, "Composed research artifacts are not approved for paper or live execution.", ct).ConfigureAwait(false);
                if (artifact.Route == StrategyAuthoringRoute.QuantScript)
                    return await DeferAsync(run, "QuantScript activation requires a supported execution runtime.", ct).ConfigureAwait(false);
                if (artifact.Route == StrategyAuthoringRoute.Designer)
                {
                    if (run.ParameterSet?.ContainsKey(DesignerStrategyVersion.VersionKey) == true ||
                        artifact.Parameters.ContainsKey(DesignerStrategyVersion.VersionKey))
                    {
                        if (run.ParameterSet?.ContainsKey(DesignerStrategyVersion.VersionKey) != true ||
                            run.ExecutionRealism is null || artifact.DesignerDocument is null ||
                            !StrategyRunRepositoryVisibility.TryGetRetainedScope(run, out var artifactScope) ||
                            !string.Equals(artifactId, StrategyArtifact.FromScopedDesigner(
                                artifact.DesignerDocument,
                                new StrategyRunReadScope(artifactScope.TenantId, artifactScope.CompanyId),
                                run.ExecutionRealism).ComputeId(), StringComparison.Ordinal))
                            return await DeferAsync(run,
                                "The scoped Designer artifact differs from the retained strategy scope or execution settings.", ct)
                                .ConfigureAwait(false);
                    }
                    creationParameters = new Dictionary<string, string>(run.ParameterSet ?? new Dictionary<string, string>(),
                        StringComparer.OrdinalIgnoreCase)
                    {
                        [DesignerDocumentLiveSource.RetainedArtifactParameterKey] = artifactId
                    };
                }
            }

            if (!_catalog.TryCreate(run.StrategyId, creationParameters, out var strategy, out var failureReason) || strategy is null)
            {
                return await DeferAsync(run, failureReason ?? "No live strategy implementation available.", ct).ConfigureAwait(false);
            }

            if (artifact is { Route: StrategyAuthoringRoute.Code })
            {
                var implementation = strategy is BacktestStrategyLiveAdapter adapter ? adapter.ImplementationType : strategy.GetType();
                var effective = StrategyArtifact.CaptureCodeParameters(strategy, run.ParameterSet ?? new Dictionary<string, string>());
                try
                {
                    if (artifact.SourceRevision != StrategyArtifact.CodeRevision(implementation) ||
                        artifact.Parameters.Any(pair => !effective.TryGetValue(pair.Key, out var value) || pair.Value != value))
                        return await DeferAsync(run, "The executable strategy or its inputs differ from the approved revision.", ct).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "Could not verify the executable revision for run {RunId}.", run.RunId);
                    return await DeferAsync(run, "The executable strategy revision could not be verified.", ct).ConfigureAwait(false);
                }
            }

            var universe = artifact is null ? ResolveUniverse(run) :
                artifact.Universe.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (universe.Count == 0)
            {
                return await DeferAsync(
                    run,
                    "Run has no trading universe: set the 'symbols' run parameter or configure " +
                    $"{LiveTradingEngineOptions.SectionKey}:DefaultSymbols.",
                    ct).ConfigureAwait(false);
            }

            PaperRunOrderContext? paperOrders = null;
            if (run.ParameterSet?.ContainsKey(DesignerStrategyVersion.VersionKey) == true)
            {
                if (_designerPaper is null || _orderManager is not OrderManagementSystem oms ||
                    _orderGateway.Mode != Meridian.Execution.Sdk.ExecutionMode.Paper)
                    return await DeferAsync(run, "Scoped Designer paper execution is unavailable on this host.", ct)
                        .ConfigureAwait(false);

                var prepared = await _designerPaper.PrepareAsync(run, oms, universe.ToArray(), ct).ConfigureAwait(false);
                if (prepared.Context is null)
                    return await DeferAsync(run, prepared.Blocker!, ct).ConfigureAwait(false);
                paperOrders = prepared.Context;
            }

            var fillQueueCapacity = Math.Max(1, _options.FillReportQueueCapacity);
            var runPortfolioState = paperOrders is null ? _portfolioState
                : new DesignerPaperPortfolioState(paperOrders, _feedAdapter);
            var accountingFinancialAccountId = run.RunType == RunType.Paper ? run.FundAccountId?.ToString("D") : null;
            var restorePaused = run.TerminalStatus == Meridian.Contracts.Workstation.StrategyRunStatus.Paused;
            // A paper run with a fund account observes that scoped account (a Designer paper run,
            // its own session). Any other run, on its first activation, trades against its own
            // book: the shared portfolio's value now, moved only by its own fills and charges. A
            // run that has been active before (recovered after a host restart, or restored paused)
            // may already hold positions, and so may one whose retained history cannot rule it out.
            // Its latest event is not enough to tell: a deferred or interrupted restart replaces
            // the event that said the run was active. Its journal retains the fills it was told about, but not
            // any the broker made while the host was down, so it cannot rebuild the book; a new book
            // would show it holding nothing it bought and it could buy again. It keeps the shared
            // portfolio view, and its metrics book starts at this activation.
            StrategyRunActivationHistory activationHistory;
            try
            {
                activationHistory = await _repository.GetActivationHistoryAsync(run, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not read the activation history of run {RunId}.", run.RunId);
                return await DeferAsync(run, "Whether this run was active before could not be verified.", ct).ConfigureAwait(false);
            }
            var firstActivation = !restorePaused && activationHistory == StrategyRunActivationHistory.NeverActive && run.LastLifecycleEvent is
                StrategyRunLifecycleEventType.Started or
                StrategyRunLifecycleEventType.StartRequested or
                StrategyRunLifecycleEventType.StartFailed or
                StrategyRunLifecycleEventType.ActivationDeferred;
            var runBook = !firstActivation || accountingFinancialAccountId is not null ? null : new LiveRunBook(
                _portfolioState.PortfolioValue,
                BacktestDefaults.DefaultBrokerageAccountId,
                _orderGateway.BrokerName);
            var context = new LiveStrategyExecutionContext(_orderGateway, _feedAdapter, runPortfolioState, universe,
                BacktestDefaults.DefaultBrokerageAccountId, accountingFinancialAccountId,
                accountingStrategyRunId: accountingFinancialAccountId is null ? null : run.RunId, runBook)
            {
                DecisionAgreement = _decisionAgreement
            };
            if (!firstActivation && paperOrders is null &&
                await FindUnrecoverableHoldingsAsync(run, context, ct).ConfigureAwait(false) is { } holdingsBlock)
                return await DeferAsync(run, holdingsBlock, ct).ConfigureAwait(false);
            if (restorePaused)
            {
                strategy = new RestoredPausedLiveStrategy(strategy, context);
            }
            // Retained with the activation so a later promotion review can say whether paper fills
            // could have been priced on stale quotes or a placeholder. A host that cannot say, or a run
            // that was active before without a record, leaves it unrecorded.
            if (run.RunType == RunType.Paper)
                run = run.WithPaperFillPricing(_paperFillPricing?.Invoke());

            if (run.Budget is not null && _runBudgets is null)
                return await DeferAsync(run, "This host cannot enforce the run's budget.", ct).ConfigureAwait(false);
            var budget = run.Budget is { } approved ? new StrategyRunBudgetTracker(approved) : null;

            var session = new LiveStrategyRunSession(
                run,
                strategy,
                context,
                _feed,
                _orderManager,
                _repository,
                _auditTrail,
                _loggerFactory.CreateLogger<LiveStrategyRunSession>(),
                useSynchronousFillFallback: _orderManager is not OrderManagementSystem,
                fillReportQueueCapacity: fillQueueCapacity,
                paperOrders: paperOrders,
                ledgerJournals: _ledgerJournals,
                decisionTraces: _decisionTraces,
                mayHaveBeenActive: activationHistory != StrategyRunActivationHistory.NeverActive,
                budget: budget);

            session.SetObservationStore(_observations, _observationSignal);

            var activeRun = new ActiveRun(session, fillQueueCapacity);
            session.SetLifecycleControlGate(activeRun.ControlGate);
            session.SetReportAdmissionCloser(
                () =>
                {
                    activeRun.BeginStopping();
                    activeRun.CompleteReportAdmission();
                },
                AcceptedFillDrainTimeout);
            lock (_disposeSync)
            {
                // This commit check and DisposeAsync's admission close share one lock. A launch is
                // therefore either visible to shutdown or deferred; it cannot materialize after
                // the shutdown snapshot and escape lifecycle ownership.
                if (_disposed != 0)
                {
                    activeRun.CompleteReportAdmission();
                    session.CompleteExecutionReportAdmission();
                    return RunLaunchResult.Deferred("The live trading engine is shutting down.");
                }

                if (_endedIdleRuns.Contains(run.RunId))
                {
                    activeRun.CompleteReportAdmission();
                    session.CompleteExecutionReportAdmission();
                    return RunLaunchResult.Deferred("Run has already ended.");
                }

                if (!_activeRuns.TryAdd(run.RunId, activeRun))
                {
                    activeRun.CompleteReportAdmission();
                    session.CompleteExecutionReportAdmission();
                    return RunLaunchResult.Success();
                }

                if (_activeRuns.Values.Any(active => !ReferenceEquals(active, activeRun) &&
                                                    active.Session.StrategyId == run.StrategyId))
                {
                    _activeRuns.TryRemove(run.RunId, out _);
                    activeRun.CompleteReportAdmission();
                    session.CompleteExecutionReportAdmission();
                    return RunLaunchResult.Deferred("This strategy already has an active run.");
                }

                if (budget is not null)
                    _runBudgets!.Track(run.RunId, budget);
            }

            try
            {
                StartReportPumpIfNeeded();
                activeRun.StartDeliveryWorker(async () =>
                {
                    try
                    {
                        await DeliverReportsToRunAsync(activeRun).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        session.RequestFailure(exception);
                        throw;
                    }
                    finally
                    {
                        session.CompleteExecutionReportAdmission();
                    }
                });

                if (_portfolioRegistry is not null &&
                    runPortfolioState is Meridian.Execution.Models.IMultiAccountPortfolioState runPortfolio)
                {
                    _portfolioRegistry.Register(run.RunId, runPortfolio);
                }

                _lifecycleManager.RegisterSession(strategy, run,
                    token => StopActiveRunAsync(activeRun).WaitAsync(token), activeRun.ControlGate,
                    canControl: () => !activeRun.Stopping && Volatile.Read(ref _disposed) == 0 &&
                                      _activeRuns.TryGetValue(run.RunId, out var current) && ReferenceEquals(current, activeRun));
                activeRun.Execution = Task.Run(
                    async () =>
                    {
                        try
                        {
                            return await session.ExecuteAsync(_engineCts.Token).ConfigureAwait(false);
                        }
                        finally
                        {
                            activeRun.CompleteReportAdmission();
                            try
                            {
                                await activeRun.Delivery.ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex,
                                    "Execution-report delivery worker for run {RunId} faulted during retirement.",
                                    run.RunId);
                            }

                            _activeRuns.TryRemove(run.RunId, out _);
                            _lifecycleManager?.MarkSessionEnded(run.StrategyId, run.RunId);
                            _portfolioRegistry?.Deregister(run.RunId);
                        }
                    },
                    CancellationToken.None);
                activeRun.CompleteInitialization();
            }
            catch (Exception ex)
            {
                _activeRuns.TryRemove(run.RunId, out _);
                _lifecycleManager?.MarkSessionEnded(run.StrategyId, run.RunId);
                _portfolioRegistry?.Deregister(run.RunId);
                activeRun.CompleteReportAdmission();
                session.CompleteExecutionReportAdmission();
                activeRun.CompleteInitialization();
                return await DeferAsync(
                    run,
                    $"The live run could not initialize its execution-report lifecycle: {ex.Message}",
                    ct).ConfigureAwait(false);
            }

            _logger.LogInformation(
                "Live trading engine attached run {RunId} (strategy {StrategyId}, mode {RunType}, universe [{Universe}])",
                run.RunId, run.StrategyId, run.RunType, string.Join(", ", universe));
            await RecordAuditAsync(
                run,
                action: restorePaused ? "LiveRunRestoredPaused" : "LiveRunActivated",
                outcome: restorePaused ? "Paused" : "Activated",
                message: restorePaused ? "Paused control state restored; explicit resume is required."
                    : $"Run activated with universe [{string.Join(", ", universe)}].",
                ct).ConfigureAwait(false);

            return RunLaunchResult.Success();
        }
    }

    /// <summary>
    /// Stops an active run, records its terminal state and metrics, and returns whether the
    /// run was active on this engine.
    /// </summary>
    public async Task<bool> StopRunAsync(string runId, CancellationToken ct = default)
        => await StopRunWithOutcomeAsync(runId, ct).ConfigureAwait(false) is not null;

    /// <summary>
    /// Stops a specific run through its session and returns verified retained completion evidence.
    /// A null result means the run was not active. Cancellation stops waiting, while shutdown
    /// continues to drain admitted reports and retain its final outcome.
    /// </summary>
    public async Task<VerifiedOperationOutcome?> StopRunWithOutcomeAsync(string runId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        if (!_activeRuns.TryGetValue(runId, out var activeRun))
        {
            return null;
        }

        return await StopActiveRunAsync(activeRun).WaitAsync(ct).ConfigureAwait(false);
    }

    private Task<VerifiedOperationOutcome> StopActiveRunAsync(ActiveRun activeRun)
    {
        activeRun.BeginStopping();
        activeRun.Session.RequestCompletion();
        return activeRun.GetOrStartStop(() => StopActiveRunCoreAsync(activeRun));
    }

    /// <summary>
    /// How long a stop or a self-finishing session waits for OMS-accepted fills to be admitted
    /// before closing report admission.
    /// </summary>
    private TimeSpan AcceptedFillDrainTimeout => _options.StopFillDrainTimeout > TimeSpan.Zero
        ? _options.StopFillDrainTimeout
        : TimeSpan.Zero;

    private async Task<VerifiedOperationOutcome> StopActiveRunCoreAsync(ActiveRun activeRun)
    {
        await activeRun.Initialized.ConfigureAwait(false);
        await activeRun.ControlGate.WaitAsync().ConfigureAwait(false);
        try
        {
            activeRun.Session.CloseOutboundOrderAdmission();

            // A fill the OMS already accepted (and handed to accounting) may still be on its way
            // through the shared report pump. Closing admission now would reject it as
            // undeliverable and fail a run the operator asked to stop cleanly, so let accepted
            // fills be admitted for the session first.
            var drainTimeout = AcceptedFillDrainTimeout;
            if (!await activeRun.Session.WaitForAcceptedFillDeliveryAsync(drainTimeout).ConfigureAwait(false))
            {
                _logger.LogWarning(
                    "Run {RunId} stop proceeded before every OMS-accepted fill was admitted to its session (drain timeout {Timeout}).",
                    activeRun.Session.RunId,
                    drainTimeout);
            }

            activeRun.CompleteReportAdmission();
            try
            {
                await activeRun.Delivery.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                activeRun.Session.RequestFailure(exception);
            }

            activeRun.Session.RequestStop(completeRun: true);
        }
        finally
        {
            activeRun.ControlGate.Release();
        }

        // Finalization waits for admitted lifecycle controls after draining reports. Do not
        // hold that same gate while awaiting the session's callbacks and retained receipt.
        var outcome = await (activeRun.Execution ?? throw new InvalidOperationException(
            "The live run did not initialize its session execution.")).ConfigureAwait(false);
        // Host suspension may have crossed its final return boundary just before the
        // operator intent arrived. Cleanup is already drained; retain completion only.
        if (outcome is null || activeRun.Session.RequiresOperatorCompletion)
        {
            outcome = await activeRun.Session.CompleteSuspendedRunAsync().ConfigureAwait(false);
        }
        VerifiedOperationOutcomeValidator.ValidateAndThrow(outcome);
        return outcome;
    }

    /// <summary>Explicitly resumes an owned paused run using its retained execution context.</summary>
    public async Task<bool> ResumeRunAsync(string runId, CancellationToken ct = default)
    {
        var outcome = await ResumeRunWithOutcomeAsync(runId, ct).ConfigureAwait(false);
        return outcome?.State == Meridian.Contracts.Operations.OperationTerminalState.Succeeded;
    }

    /// <summary>Resumes a paused run and returns its retained lifecycle receipt.</summary>
    public async Task<Meridian.Contracts.Operations.VerifiedOperationOutcome?> ResumeRunWithOutcomeAsync(
        string runId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        using var launchLease = TryEnterLaunch();
        if (launchLease is null)
        {
            return null;
        }
        if (!_activeRuns.TryGetValue(runId, out var activeRun))
        {
            // A paused run can be deferred because another run owned this strategy at
            // startup. Attach only this requested run once that earlier owner has stopped.
            var retained = await _repository.GetRunByIdAsync(runId, ct).ConfigureAwait(false);
            if (retained is not { EndedAt: null, TerminalStatus: Meridian.Contracts.Workstation.StrategyRunStatus.Paused } ||
                _activeRuns.Values.Any(active => active.Session.StrategyId == retained.StrategyId))
            {
                return null;
            }
            var launch = await TryLaunchAsync(retained, ct).ConfigureAwait(false);
            if (!launch.Launched || !_activeRuns.TryGetValue(runId, out activeRun))
            {
                return null;
            }
        }

        await activeRun.Initialized.WaitAsync(ct).ConfigureAwait(false);
        if (activeRun.Session.RunType == RunType.Live && _liveAuthorizations is not null)
        {
            var run = await _repository.GetRunByIdAsync(runId, ct).ConfigureAwait(false);
            if (run is null)
                return null;
            if (await CheckLiveAuthorizationAsync(run, ct).ConfigureAwait(false) is { } authorizationBlock)
            {
                _logger.LogWarning("Live run {RunId} cannot resume: {Reason}.", runId, authorizationBlock);
                return null;
            }
        }
        return await _lifecycleManager.ResumeRunAsync(
            activeRun.Session.Strategy,
            runId,
            activeRun.Session.ExecutionContext,
            activeRun.Session.RunType,
            ct,
            canResume: () => _activeRuns.TryGetValue(runId, out var current) && ReferenceEquals(current, activeRun)
                             && activeRun.Session.IsPaused && !activeRun.Stopping && Volatile.Read(ref _disposed) == 0)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Startup sweep: re-activates promoted paper/live runs that were recorded but never
    /// finished (host restart, engine previously missing). Returns the number of runs
    /// activated.
    /// </summary>
    private async Task<string?> CheckLiveAuthorizationAsync(StrategyRunEntry run, CancellationToken ct)
    {
        if (_liveAuthorizations is null)
            return null;
        try
        {
            return (await _liveAuthorizations.CheckRunAsync(run, ct).ConfigureAwait(false)).Reason;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Live authorization for run {RunId} could not be verified.", run.RunId);
            return "The live strategy authorization could not be verified.";
        }
    }

    public async Task<int> ResumePendingRunsAsync(CancellationToken ct = default)
    {
        if (!_options.Enabled)
        {
            return 0;
        }

        var resumed = 0;
        await foreach (var run in _repository.GetAllRunsAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (run.RunType is not (RunType.Paper or RunType.Live)
                || run.EndedAt.HasValue
                || !HasOpenControlStatus(run))
            {
                continue;
            }

            var result = await TryLaunchAsync(run, ct).ConfigureAwait(false);
            if (result.Launched && run.TerminalStatus != Meridian.Contracts.Workstation.StrategyRunStatus.Paused)
            {
                resumed++;
            }
            else if (!result.Launched)
            {
                _logger.LogInformation(
                    "Run {RunId} (strategy {StrategyId}) was not resumed: {Reason}",
                    run.RunId, run.StrategyId, result.Reason);
            }
        }

        if (resumed > 0)
        {
            _logger.LogInformation("Live trading engine resumed {Count} pending run(s).", resumed);
        }

        return resumed;
    }

    private static bool HasOpenControlStatus(StrategyRunEntry run) => run.TerminalStatus is
        null or StrategyRunStatus.Pending or StrategyRunStatus.Running or StrategyRunStatus.Paused;

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        lock (_disposeSync)
        {
            if (_disposeTask is not null)
            {
                return new ValueTask(_disposeTask);
            }

            Volatile.Write(ref _disposed, 1);
            foreach (var activeRun in _activeRuns.Values)
            {
                activeRun.BeginStopping();
                activeRun.Session.CloseOutboundOrderAdmission();
            }

            var launchesDrained = _activeLaunches == 0
                ? Task.CompletedTask
                : (_launchesDrained ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously)).Task;

            // Closing engine launch admission and OMS outbound-order admission occurs under this
            // one lifecycle critical section. OMS operations that crossed their own gate first
            // remain admitted and are drained; later submissions fail closed.
            var omsShutdown = _orderManager is IOrderManagementLifecycle lifecycle
                ? lifecycle.StopAsync()
                : null;
            _disposeTask = DisposeCoreAsync(launchesDrained, omsShutdown);
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync(Task launchesDrained, Task? omsShutdown)
    {
        var shutdownFailures = new List<Exception>();

        // An admitted launch either committed its run before the lifecycle gate closed or observed
        // shutdown and deferred. No launch can appear after this barrier.
        await launchesDrained.ConfigureAwait(false);

        // Keep the subscription pump, per-run delivery workers, and session event loops alive while
        // OMS order operations and dequeued gateway reports complete their authoritative handoffs.
        if (omsShutdown is not null)
        {
            try
            {
                await omsShutdown.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                shutdownFailures.Add(ex);
                _logger.LogError(ex, "Order management shutdown failed while live fill consumers remained active.");
            }
        }

        Task? reportPump;
        lock (_pumpLock)
        {
            reportPump = _reportPumpTask;
        }

        if (reportPump is not null)
        {
            try
            {
                await reportPump.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_engineCts.IsCancellationRequested)
            {
                // Expected only if another shutdown path already cancelled the engine token.
            }
            catch (Exception ex)
            {
                shutdownFailures.Add(ex);
                _logger.LogError(ex, "Execution report pump faulted during engine shutdown.");
            }
        }

        var activeRuns = _activeRuns.Values.ToArray();
        foreach (var activeRun in activeRuns)
        {
            activeRun.CompleteReportAdmission();
        }

        var deliveryWorkers = activeRuns.Select(static activeRun => activeRun.Delivery).ToArray();
        if (deliveryWorkers.Length > 0)
        {
            try
            {
                await Task.WhenAll(deliveryWorkers).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                shutdownFailures.Add(ex);
                _logger.LogError(ex, "One or more per-run execution-report delivery workers failed during shutdown.");
            }
        }

        // Leave run entries open so a restarted host resumes them; only the sessions stop after
        // every report admitted before the OMS/subscription boundary has drained.
        foreach (var activeRun in activeRuns)
        {
            // A resume must finish its warmup and retained transition before suspension can
            // close that context. Release before awaiting execution: operator stop owns this
            // same gate while it waits for the session's completion receipt.
            await activeRun.ControlGate.WaitAsync().ConfigureAwait(false);
            try
            {
                activeRun.Session.RequestStop(completeRun: false);
            }
            finally
            {
                activeRun.ControlGate.Release();
            }
        }

        try
        {
            await _engineCts.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            shutdownFailures.Add(ex);
        }

        var executions = activeRuns
            .Select(static activeRun => activeRun.Execution)
            .Where(static execution => execution is not null)
            .Cast<Task>()
            .ToArray();
        if (executions.Length > 0)
        {
            try
            {
                await Task.WhenAll(executions).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                shutdownFailures.Add(ex);
                _logger.LogError(ex, "One or more live sessions faulted during engine shutdown.");
            }
        }

        // An authority-drift pause still in flight observes the cancellation; let it finish before
        // the engine token is disposed. These tasks never fault.
        await Task.WhenAll(_authorityPauses.Values.ToArray()).ConfigureAwait(false);

        // Container disposal will later dispose the manager. Release only these exact drained
        // instances so it cannot issue a second stop and finalize retained paused/open runs.
        foreach (var activeRun in activeRuns)
        {
            await _lifecycleManager.UnregisterAsync(activeRun.Session.Strategy).ConfigureAwait(false);
        }

        _engineCts.Dispose();

        if (shutdownFailures.Count == 1)
        {
            throw shutdownFailures[0];
        }

        if (shutdownFailures.Count > 1)
        {
            throw new AggregateException(shutdownFailures);
        }
    }

    private LaunchLease? TryEnterLaunch()
    {
        lock (_disposeSync)
        {
            if (_disposed != 0)
            {
                return null;
            }

            checked
            {
                _activeLaunches++;
            }

            return new LaunchLease(this);
        }
    }

    private void ExitLaunch()
    {
        lock (_disposeSync)
        {
            _activeLaunches--;
            if (_activeLaunches == 0)
            {
                _launchesDrained?.TrySetResult();
            }
        }
    }

    private IReadOnlySet<string> ResolveUniverse(StrategyRunEntry run)
    {
        static IEnumerable<string> Split(string raw) =>
            raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (run.ParameterSet is { } parameters)
        {
            if (parameters.TryGetValue("symbols", out var multi) && !string.IsNullOrWhiteSpace(multi))
            {
                symbols.UnionWith(Split(multi));
            }

            if (parameters.TryGetValue("symbol", out var single) && !string.IsNullOrWhiteSpace(single))
            {
                symbols.UnionWith(Split(single));
            }
        }

        // A null-valued configuration binding can leave DefaultSymbols null despite the
        // non-null property default; treat that the same as "no fallback configured".
        if (symbols.Count == 0 && _options.DefaultSymbols is { } defaultSymbols)
        {
            symbols.UnionWith(defaultSymbols.Where(static symbol => !string.IsNullOrWhiteSpace(symbol)));
        }

        return symbols;
    }

    /// <summary>
    /// Starts the shared OMS accounted execution-report pump once. The pump itself creates and
    /// owns the subscription so every exit path unsubscribes in its <c>finally</c> block.
    /// </summary>
    private void StartReportPumpIfNeeded()
    {
        if (_orderManager is not OrderManagementSystem oms)
        {
            return;
        }

        lock (_pumpLock)
        {
            if (_reportPumpTask is null)
            {
                // Calling the async method directly runs subscription creation synchronously up to
                // its first read await, so launch fails deterministically if OMS admission closed.
                _reportPumpTask = PumpExecutionReportsAsync(oms, _engineCts.Token);
            }
            else if (_reportPumpTask.IsCompleted)
            {
                throw new InvalidOperationException(
                    "The authoritative execution-report pump exited before engine shutdown.",
                    _reportPumpTask.Exception);
            }
        }
    }

    private async Task PumpExecutionReportsAsync(
        OrderManagementSystem oms,
        CancellationToken ct)
    {
        var subscription = oms.SubscribeLosslessExecutionReports(
            subscriberName: "live-trading-engine",
            undeliverableHandler: AccountUndeliverableExecutionReportAsync);
        var subscriptionFailed = false;
        try
        {
            await foreach (var report in subscription.Reports.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var clientOrderId = report.ClientOrderId ?? report.OrderId;
                if (!LiveStrategyRunSession.TryParseRunId(clientOrderId, out var runId))
                {
                    continue;
                }

                if (_activeRuns.TryGetValue(runId, out var activeRun)
                    && activeRun.TryAdmitReport(report))
                {
                    continue;
                }

                await AccountUndeliverableExecutionReportAsync(
                        report,
                        !_activeRuns.TryGetValue(runId, out var currentRun)
                            ? $"Run '{runId}' retired before the report reached its session."
                            : currentRun.ReportAdmissionClosed
                                ? $"Run '{runId}' closed report admission before the report reached its session."
                                : $"Run '{runId}' reached its bounded delivery capacity.",
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            subscriptionFailed = true;
            try
            {
                await subscription.FailAsync(ex).ConfigureAwait(false);
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException(
                    "The live execution-report consumer and its fail-closed cleanup both failed.",
                    ex,
                    cleanupFailure);
            }

            throw;
        }
        finally
        {
            if (!subscriptionFailed)
            {
                await subscription.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task DeliverReportsToRunAsync(ActiveRun activeRun)
    {
        await foreach (var report in activeRun.Reports.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            try
            {
                await activeRun.Session
                    .EnqueueExecutionReportAsync(report, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                await AccountUndeliverableExecutionReportAsync(
                        report,
                        $"Run '{activeRun.Session.RunId}' closed its fill inbox before delivery.",
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await AccountUndeliverableExecutionReportAsync(
                        report,
                        $"Run '{activeRun.Session.RunId}' rejected fill delivery: {ex.Message}",
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }

        activeRun.Session.CompleteExecutionReportAdmission();
    }

    private async ValueTask AccountUndeliverableExecutionReportAsync(
        ExecutionSdk.ExecutionReport report,
        string reason,
        CancellationToken ct)
    {
        var clientOrderId = report.ClientOrderId ?? report.OrderId;
        if (!LiveStrategyRunSession.TryParseRunId(clientOrderId, out var runId))
        {
            throw new OrderManagementSystem.ExecutionReportDeliveryException(
                report,
                $"{reason} The report has no live-run identity.");
        }

        var failure = new InvalidOperationException(
            $"Accepted execution report for run '{runId}' could not reach its strategy session. "
            + $"Order '{clientOrderId}', gateway order '{report.GatewayOrderId ?? "missing"}', "
            + $"report {report.ReportType}, status {report.OrderStatus}, symbol '{report.Symbol}', "
            + $"side {report.Side}, order quantity "
            + $"{report.OrderQuantity.ToString(System.Globalization.CultureInfo.InvariantCulture)}, fill "
            + $"{report.FilledQuantity.ToString(System.Globalization.CultureInfo.InvariantCulture)} at "
            + $"{report.FillPrice?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "missing"}, "
            + $"commission {report.Commission?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "missing"}, "
            + $"report time {report.Timestamp:O}. {reason}");

        _activeRuns.TryGetValue(runId, out var activeRun);
        activeRun?.CompleteReportAdmission();

        Exception? repositoryFailure = null;
        try
        {
            var retainedRun = await _repository.GetRunByIdAsync(runId, CancellationToken.None).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"No retained strategy run '{runId}' exists for the late fill.");
            if (retainedRun is { EndedAt: not null, TerminalStatus: StrategyRunStatus.Failed })
            {
                // The run's outcome is already explicitly failed. Appending a second Failed is not
                // a valid transition and would move its retained end timestamp; the audit row
                // below still records this particular undelivered report.
                _logger.LogWarning(
                    "Run {RunId} is already retained as failed; undelivered report for order {OrderId} is recorded in the audit trail only.",
                    runId,
                    clientOrderId);
            }
            else
            {
                await _repository.RecordLifecycleEventAsync(
                        retainedRun.Fail(failure, "An accepted broker fill could not reach the live strategy session."),
                        StrategyRunLifecycleEventType.Failed,
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            repositoryFailure = ex;
        }

        var auditRetained = false;
        if (_auditTrail is not null)
        {
            try
            {
                await _auditTrail.RecordAsync(new ExecutionAuditEntry(
                        AuditId: $"audit-{Guid.NewGuid():N}",
                        Category: "Execution",
                        Action: "LiveRunFillDeliveryFailed",
                        Outcome: "Failed",
                        OccurredAt: DateTimeOffset.UtcNow,
                        Actor: ActorId,
                        BrokerName: _orderGateway.BrokerName,
                        OrderId: clientOrderId,
                        RunId: runId,
                        Symbol: report.Symbol,
                        CorrelationId: runId,
                        Message: failure.Message,
                        Reason: "strategy-fill-undeliverable",
                        Scope: $"run:{runId}/order:{clientOrderId}",
                        Metadata: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["reportType"] = report.ReportType.ToString(),
                            ["orderStatus"] = report.OrderStatus.ToString(),
                            ["side"] = report.Side.ToString(),
                            ["orderQuantity"] = report.OrderQuantity.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["filledQuantity"] = report.FilledQuantity.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["fillPrice"] = report.FillPrice?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "missing",
                            ["commission"] = report.Commission?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "missing",
                            ["gatewayOrderId"] = report.GatewayOrderId ?? string.Empty,
                            ["reportTimestampUtc"] = report.Timestamp.ToUniversalTime().ToString("O")
                        }), CancellationToken.None)
                    .ConfigureAwait(false);
                auditRetained = true;
            }
            catch (Exception ex)
            {
                repositoryFailure = repositoryFailure is null
                    ? ex
                    : new AggregateException(repositoryFailure, ex);
            }
        }

        activeRun?.Session.RequestFailure(failure);
        _logger.LogError(
            failure,
            "Live execution report for run {RunId}, order {OrderId}, was not delivered to its session.",
            runId,
            clientOrderId);

        if (repositoryFailure is not null && !auditRetained)
        {
            throw new OrderManagementSystem.ExecutionReportDeliveryException(
                report,
                $"{reason} Neither the run repository nor durable execution audit retained the failure: {repositoryFailure.Message}");
        }
    }

    /// <summary>
    /// Says why a run that was active before cannot continue on the in-process paper portfolio: its
    /// journal retains open holdings that portfolio does not show, so the strategy would see none
    /// and could buy them again. That portfolio is Meridian's own and, unless the host restores it
    /// from a posted book, starts empty with each host. A broker's portfolio is not checked: it is
    /// observed again after a restart, may not have been yet, and order routing waits for it.
    /// </summary>
    private async Task<string?> FindUnrecoverableHoldingsAsync(
        StrategyRunEntry run, LiveStrategyExecutionContext context, CancellationToken ct)
    {
        if (_ledgerJournals is null || _portfolioState is not PaperTradingPortfolio)
            return null;

        try
        {
            var retained = await LiveRunJournal.ReadOpenQuantitiesAsync(_ledgerJournals, run.RunId, ct).ConfigureAwait(false);
            if (retained is null)
                return "This run may have been active before, and no journal retains everything it bought since it started. The paper " +
                       "portfolio starts empty with each host, so starting the run could buy its holdings again. Promote a new run.";
            if (retained.Count == 0)
                return null;

            var visible = context.Positions;
            var missing = retained
                .Where(pair => !visible.TryGetValue(pair.Key, out var held) ||
                    Math.Sign(held.ExactQuantity) != Math.Sign(pair.Value) ||
                    Math.Abs(held.ExactQuantity) < Math.Abs(pair.Value))
                .OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(static pair => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{pair.Key} {pair.Value:G29}"))
                .ToArray();
            return missing.Length == 0
                ? null
                : $"This run was active before and its journal still holds {string.Join(", ", missing)}, which the paper portfolio " +
                  "does not show. Starting it could buy those holdings again. Restore the paper portfolio, or promote a new run.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not compare the retained holdings of run {RunId} with the paper portfolio.", run.RunId);
            return "This run was active before, and what it holds could not be verified from its journal and the paper portfolio.";
        }
    }

    private async Task<RunLaunchResult> DeferAsync(StrategyRunEntry run, string reason, CancellationToken ct)
    {
        // Normalised here rather than trusted from the caller: the catalog path passes
        // `failureReason ?? "..."`, which substitutes for null but not for a whitespace reason, and a
        // blank one would make the lifecycle transition below throw and cost the run its visible state.
        reason = string.IsNullOrWhiteSpace(reason) ? "No live strategy implementation available." : reason.Trim();
        lock (_disposeSync)
        {
            // This attempt read the run before it was ended. Recording it would reopen the run.
            if (_endedIdleRuns.Contains(run.RunId))
                return RunLaunchResult.Deferred("Run has already ended.");
        }

        _logger.LogWarning(
            "Run {RunId} (strategy {StrategyId}) was not activated: {Reason}",
            run.RunId, run.StrategyId, reason);

        // The deferral has to reach the run itself, not only the audit trail. An operator reads run
        // state, not execution-audit rows, and RecordAuditAsync below no-ops entirely when no audit
        // trail is registered -- so a promoted run could sit looking promoted, never activate, and
        // leave nothing but a log line to say why (#2726). Recorded first for that reason: if only
        // one channel can retain the deferral, it should be the operator-visible one.
        try
        {
            await _repository.RecordLifecycleEventAsync(
                    run.WithPaperFillPricingDeferred().ActivationDeferred(reason),
                    StrategyRunLifecycleEventType.ActivationDeferred,
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Deferral is not itself a failure, so this must not throw: doing so would turn a run the
            // engine declined into an exception on the promotion path and could stall the launch of
            // every run behind it. The audit row below remains as the second channel.
            _logger.LogError(
                ex,
                "Run {RunId} was deferred ({Reason}) but the deferral could not be recorded on the run, "
                + "so it is not visible in run state.",
                run.RunId,
                reason);
        }

        if (run.Budget is { } unused)
            _runBudgets?.TrackIdle(run.RunId, unused);

        await RecordAuditAsync(run, "LiveRunActivationDeferred", "Deferred", reason, ct).ConfigureAwait(false);
        return RunLaunchResult.Deferred(reason);
    }

    private async Task RecordAuditAsync(
        StrategyRunEntry run,
        string action,
        string outcome,
        string message,
        CancellationToken ct)
    {
        if (_auditTrail is null)
        {
            return;
        }

        try
        {
            await _auditTrail.RecordAsync(new ExecutionAuditEntry(
                AuditId: Guid.NewGuid().ToString("N"),
                Category: "Execution",
                Action: action,
                Outcome: outcome,
                OccurredAt: DateTimeOffset.UtcNow,
                Actor: ActorId,
                RunId: run.RunId,
                CorrelationId: run.RunId,
                Message: message,
                Scope: $"run:{run.RunId}/strategy:{run.StrategyId}/mode:{run.RunType}"), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Live engine audit entry {Action} for run {RunId} could not be recorded.", action, run.RunId);
        }
    }

    private sealed class ActiveRun
    {
        private readonly Channel<ExecutionSdk.ExecutionReport> _reports;
        private readonly TaskCompletionSource _initialized =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reportAdmissionClosed;
        private readonly object _stopSync = new();
        private Task<VerifiedOperationOutcome>? _stop;
        private int _stopping;

        public ActiveRun(LiveStrategyRunSession session, int reportCapacity)
        {
            Session = session;
            _reports = Channel.CreateBounded<ExecutionSdk.ExecutionReport>(new BoundedChannelOptions(reportCapacity)
            {
                SingleReader = true,
                // The pump is the only data writer, but run stop/session retirement can complete
                // admission concurrently with that write.
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false
            });
        }

        public LiveStrategyRunSession Session { get; }

        public bool Stopping => Volatile.Read(ref _stopping) != 0;

        public void BeginStopping() => Interlocked.Exchange(ref _stopping, 1);

        public SemaphoreSlim ControlGate { get; } = new(1, 1);

        public ChannelReader<ExecutionSdk.ExecutionReport> Reports => _reports.Reader;

        public Task Delivery { get; private set; } = Task.CompletedTask;

        public Task<VerifiedOperationOutcome?>? Execution { get; set; }

        public Task<VerifiedOperationOutcome> GetOrStartStop(Func<Task<VerifiedOperationOutcome>> stop)
        {
            lock (_stopSync)
            {
                return _stop ??= stop();
            }
        }

        public Task Initialized => _initialized.Task;

        public bool ReportAdmissionClosed => Volatile.Read(ref _reportAdmissionClosed) != 0;

        public bool TryAdmitReport(ExecutionSdk.ExecutionReport report)
        {
            if (Volatile.Read(ref _reportAdmissionClosed) != 0 || !_reports.Writer.TryWrite(report))
            {
                return false;
            }

            // Counted only once queued: a queued report is delivered to the session before its
            // inbox completes, even after admission closes, so the session's accepted-fill drain
            // can treat it as settled.
            Session.RecordAdmittedReport(report);
            return true;
        }

        public void CompleteReportAdmission()
        {
            if (Interlocked.Exchange(ref _reportAdmissionClosed, 1) == 0)
            {
                Session.MarkReportAdmissionClosed();
                _reports.Writer.TryComplete();
            }
        }

        public void StartDeliveryWorker(Func<Task> worker)
        {
            ArgumentNullException.ThrowIfNull(worker);
            Delivery = Task.Run(worker, CancellationToken.None);
        }

        public void CompleteInitialization() => _initialized.TrySetResult();
    }

    private sealed class LaunchLease(LiveTradingEngine owner) : IDisposable
    {
        private LiveTradingEngine? _owner = owner;

        public void Dispose()
            => Interlocked.Exchange(ref _owner, null)?.ExitLaunch();
    }
}
