using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Execution;
using Meridian.Execution.Live;
using Meridian.Execution.Services;
using Meridian.FSharp.Trading;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using ExecutionSdk = Meridian.Execution.Sdk;
using OrderType = Meridian.Backtesting.Sdk.OrderType;
using TimeInForce = Meridian.Backtesting.Sdk.TimeInForce;

using Meridian.Strategies.Live.Designer;

namespace Meridian.Strategies.Live;

/// <summary>
/// Executes one promoted paper/live run: consumes the live market event stream, drives the
/// strategy callbacks in event order (the live analogue of <c>BacktestEngine</c>'s replay
/// loop), routes queued orders through the governed order manager, and feeds execution-report
/// fills back into <c>IBacktestStrategy.OnOrderFill</c>. Terminal run state and summary
/// metrics are durably recorded on the promoted run entry.
/// </summary>
internal sealed partial class LiveStrategyRunSession
{
    private const string ActorId = "live-trading-engine";

    /// <summary>Client-order-id prefix marker for orders originated by the live engine.</summary>
    internal const string ClientOrderIdPrefix = "mlt";

    private readonly StrategyRunEntry _run;
    private readonly ILiveStrategy _strategy;
    private readonly LiveStrategyExecutionContext _context;
    private readonly ILiveMarketEventFeed _feed;
    private readonly ExecutionSdk.IOrderManager _orderManager;
    private readonly IStrategyRepository _repository;
    private readonly ExecutionAuditTrailService? _auditTrail;
    private readonly ILogger _logger;
    private readonly bool _useSynchronousFillFallback;
    private readonly PaperRunOrderContext? _paperOrders;
    private readonly Channel<ExecutionSdk.ExecutionReport> _fillReports;
    private readonly CancellationTokenSource _stopRequested = new();
    private readonly Lock _stopSync = new();
    private readonly Dictionary<string, Order> _ordersByClientId = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string> _clientIdsByOrderId = new();
    private readonly HashSet<string> _parkedClientOrderIds = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, int> _cancellationAttempts = [];

    /// <summary>How many times a cancellation that did not take is retried before giving up.</summary>
    private const int MaxCancellationAttempts = 3;

    /// <summary>How often a drain re-checks whether OMS-accepted fills have been admitted for this run.</summary>
    private static readonly TimeSpan AcceptedFillDrainPollInterval = TimeSpan.FromMilliseconds(10);

    // Cumulative fill quantity the engine has admitted into this run's delivery path, per submitted
    // client order id. Seeded on the event loop at placement and retired with the order; advanced
    // by the engine's report pump when it admits a fill report for this run. A drain compares it
    // with the OMS-accepted quantity. An admitted report is always delivered to this session before
    // its inbox completes, so the count does not depend on the event loop still running.
    private readonly ConcurrentDictionary<string, decimal> _admittedFillQuantities = new(StringComparer.Ordinal);

    // The orders this session has placed and not yet retired, at their full quantity, readable
    // from the OMS thread that checks the run's capital budget. Seeded and retired with
    // _admittedFillQuantities; an order is retired only after its terminal fill reached the book.
    private readonly ConcurrentDictionary<string, Promotions.StrategyRunWorkingOrder> _workingOrders = new(StringComparer.Ordinal);
    private int _reportAdmissionClosed;
    private TimeSpan _acceptedFillDrainTimeout;
    private readonly LiveRunMetricsTracker _metrics;
    private readonly LiveRunBook? _book;
    private readonly ILedgerJournalLogFactory? _ledgerJournals;
    private readonly decimal _initialCapital;
    private LiveRunJournal? _journal;
    private readonly HashSet<Guid> _bookedFinancingCharges = [];
    private decimal _runFinancingCharges;
    private bool _financingMeasured;
    private readonly string _clientOrderIdPrefix;
    private readonly IStrategyDecisionTraceStore? _decisionTraceStore;
    private readonly IStrategyDecisionTraceSource? _decisionTraceSource;
    private StrategyDecisionTraceCapture? _decisionTraces;
    private bool _reportedDecisionTraceFailure;

    private DateOnly? _currentDate;
    private volatile bool _completeRunOnExit = true;
    private volatile bool _completionRequested;
    private bool _strategyStartAttempted;
    private StrategyTransitionDto? _completedCleanupTransition;
    private volatile bool _hostOnlyFinalization;
    private Exception? _suspensionEvidenceFailure;
    private Exception? _requestedFailure;
    private Action? _closeReportAdmission;
    private SemaphoreSlim? _lifecycleControlGate;
    private int _outboundOrderAdmissionClosed;

    public LiveStrategyRunSession(
        StrategyRunEntry run,
        ILiveStrategy strategy,
        LiveStrategyExecutionContext context,
        ILiveMarketEventFeed feed,
        ExecutionSdk.IOrderManager orderManager,
        IStrategyRepository repository,
        ExecutionAuditTrailService? auditTrail,
        ILogger logger,
        bool useSynchronousFillFallback,
        int fillReportQueueCapacity,
        PaperRunOrderContext? paperOrders = null,
        ILedgerJournalLogFactory? ledgerJournals = null,
        IStrategyDecisionTraceStore? decisionTraces = null)
    {
        _run = run;
        _strategy = strategy;
        _context = context;
        _feed = feed;
        _orderManager = orderManager;
        _repository = repository;
        _auditTrail = auditTrail;
        _logger = logger;
        _useSynchronousFillFallback = useSynchronousFillFallback;
        context.DecisionRunId = run.RunId;
        _paperOrders = paperOrders;
        _ledgerJournals = ledgerJournals;
        // A run observing a scoped accounting account (a paper run with a fund account, including
        // a Designer paper run's own session) is measured from that account's observations.
        // Otherwise the run's own book is the equity source: the book its strategy trades
        // against, or, for a run that has been active before, a metrics-only book from the
        // portfolio's value now, moved only by the run's own fills.
        _book = context.HasScopedAccounting ? null : context.RunBook ?? new LiveRunBook(
            context.PortfolioValue,
            BacktestDefaults.DefaultBrokerageAccountId,
            context.Gateway.BrokerName);
        _initialCapital = _book?.InitialCapital ?? context.PortfolioValue;
        _metrics = new LiveRunMetricsTracker(_initialCapital, DateTimeOffset.UtcNow);
        _clientOrderIdPrefix = BuildClientOrderIdPrefix(run.RunId);
        _decisionTraceStore = decisionTraces;
        _decisionTraceSource = ResolveDecisionTraceSource(strategy);
        _fillReports = Channel.CreateBounded<ExecutionSdk.ExecutionReport>(new BoundedChannelOptions(fillReportQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    }

    public string RunId => _run.RunId;

    public string StrategyId => _run.StrategyId;

    internal ILiveStrategy Strategy => _strategy;

    public bool IsPaused => _strategy.Status == StrategyStatus.Paused;

    public RunType RunType => _run.RunType;

    internal bool RequiresOperatorCompletion => _hostOnlyFinalization;

    public IExecutionContext ExecutionContext => _context;

    internal static string BuildClientOrderIdPrefix(string runId) => $"{ClientOrderIdPrefix}-{runId}-";

    /// <summary>
    /// The decision trace a run's strategy records, looking through the live adapter and a
    /// restored pause; null when the strategy records none.
    /// </summary>
    internal static IStrategyDecisionTraceSource? ResolveDecisionTraceSource(ILiveStrategy strategy) => strategy switch
    {
        RestoredPausedLiveStrategy restored => ResolveDecisionTraceSource(restored.Inner),
        BacktestStrategyLiveAdapter adapter => adapter.DecisionTraceSource,
        IStrategyDecisionTraceSource source => source,
        _ => null
    };

    /// <summary>
    /// The OMS identities this run gives a strategy order: the client order id it submits under
    /// and, for a run that submits governed paper intents, the intent id (the strategy order id).
    /// </summary>
    internal (string ClientOrderId, Guid? IntentId) OrderLinkFor(Guid orderId) =>
        ($"{_clientOrderIdPrefix}{orderId:N}", _paperOrders is null ? null : orderId);

    /// <summary>Extracts the run id from an engine-originated client order id, if it is one.</summary>
    internal static bool TryParseRunId(string? clientOrderId, out string runId)
    {
        runId = string.Empty;
        if (string.IsNullOrEmpty(clientOrderId)
            || !clientOrderId.StartsWith(ClientOrderIdPrefix + "-", StringComparison.Ordinal))
        {
            return false;
        }

        var remainder = clientOrderId.AsSpan(ClientOrderIdPrefix.Length + 1);
        var separatorIndex = remainder.LastIndexOf('-');
        if (separatorIndex <= 0)
        {
            return false;
        }

        runId = remainder[..separatorIndex].ToString();
        return true;
    }

    /// <summary>
    /// Queues an execution report for processing on the session's event loop. A saturated inbox
    /// applies asynchronous backpressure; it never turns an authoritative fill into a failed
    /// <c>TryWrite</c> that the strategy silently misses.
    /// </summary>
    public async ValueTask EnqueueExecutionReportAsync(
        ExecutionSdk.ExecutionReport report,
        CancellationToken ct = default)
        => await _fillReports.Writer.WriteAsync(report, ct).ConfigureAwait(false);

    /// <summary>Completes this session's fill inbox after its engine-owned delivery worker drains.</summary>
    public void CompleteExecutionReportAdmission()
        => _fillReports.Writer.TryComplete();

    /// <summary>
    /// Connects finalization to the engine-owned delivery queue before execution starts. When the
    /// session finishes on its own (its feed ends or the run fails), it waits up to
    /// <paramref name="acceptedFillDrainTimeout"/> for fills the order manager already accepted to
    /// be admitted before it closes that queue; <see cref="TimeSpan.Zero"/> closes it immediately.
    /// </summary>
    public void SetReportAdmissionCloser(Action closeReportAdmission, TimeSpan acceptedFillDrainTimeout = default)
    {
        _closeReportAdmission = closeReportAdmission ?? throw new ArgumentNullException(nameof(closeReportAdmission));
        _acceptedFillDrainTimeout = acceptedFillDrainTimeout > TimeSpan.Zero ? acceptedFillDrainTimeout : TimeSpan.Zero;
    }

    /// <summary>
    /// Records that the engine admitted <paramref name="report"/> into this run's delivery path.
    /// Called by the engine's report pump after the report is queued for this session, so an
    /// admitted fill is counted whether or not the event loop is still running.
    /// </summary>
    internal void RecordAdmittedReport(ExecutionSdk.ExecutionReport report)
    {
        if (report.OrderStatus is not (ExecutionSdk.OrderStatus.Filled or ExecutionSdk.OrderStatus.PartiallyFilled)
            || report.FilledQuantity <= 0m)
        {
            return;
        }

        var clientOrderId = report.ClientOrderId ?? report.OrderId;
        if (string.IsNullOrEmpty(clientOrderId))
        {
            return;
        }

        // Only orders this session placed and has not retired are tracked. A report for a retired
        // order (or one the session never placed) must not re-create an entry nothing will remove.
        while (_admittedFillQuantities.TryGetValue(clientOrderId, out var admitted)
               && !_admittedFillQuantities.TryUpdate(clientOrderId, admitted + report.FilledQuantity, admitted))
        {
        }
    }

    /// <summary>
    /// Records that the engine closed this run's report admission: no further report can be
    /// admitted, so a drain waiting for one ends.
    /// </summary>
    internal void MarkReportAdmissionClosed()
        => Interlocked.Exchange(ref _reportAdmissionClosed, 1);

    /// <summary>Waits for admitted start/pause commands before session cleanup begins.</summary>
    internal void SetLifecycleControlGate(SemaphoreSlim controlGate)
        => _lifecycleControlGate = controlGate ?? throw new ArgumentNullException(nameof(controlGate));

    /// <summary>
    /// Stops strategy callbacks from creating new broker work while keeping the event loop alive
    /// to consume fills for operations admitted before shutdown.
    /// </summary>
    public void CloseOutboundOrderAdmission()
        => Interlocked.Exchange(ref _outboundOrderAdmissionClosed, 1);

    /// <summary>
    /// Fails the run because an accepted broker report could not be delivered to its event loop.
    /// The first delivery failure owns the terminal reason; later reports are retained against the
    /// same failed outcome by the engine.
    /// </summary>
    public void RequestFailure(Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        lock (_stopSync)
        {
            _requestedFailure ??= failure;
            _completionRequested = true;
            _completeRunOnExit = true;
        }

        _stopRequested.Cancel();
    }

    /// <summary>
    /// Requests the session to stop. When <paramref name="completeRun"/> is false (host
    /// shutdown), the run stays open for recovery unless an explicit completion was requested.
    /// </summary>
    public void RequestStop(bool completeRun)
    {
        lock (_stopSync)
        {
            if (completeRun)
            {
                _completionRequested = true;
                _completeRunOnExit = true;
            }
            else if (!_completionRequested)
            {
                _completeRunOnExit = false;
            }
        }

        _stopRequested.Cancel();
    }

    /// <summary>Retains operator completion intent while the engine drains its delivery queue.</summary>
    public void RequestCompletion()
    {
        lock (_stopSync)
        {
            _completionRequested = true;
            _completeRunOnExit = true;
        }
    }

    /// <summary>
    /// Runs the session and returns its retained terminal receipt. A clean host shutdown leaves
    /// the run open and returns null. Failure to retain either terminal evidence or its recovery
    /// warning propagates to the caller.
    /// </summary>
    public async Task<VerifiedOperationOutcome?> ExecuteAsync(CancellationToken engineToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(engineToken, _stopRequested.Token);
        var ct = linked.Token;
        Exception? faulted = null;
        try
        {
            await OpenRunJournalAsync(ct).ConfigureAwait(false);
            await OpenDecisionTracesAsync(ct).ConfigureAwait(false);
            if (_run.TerminalStatus == StrategyRunStatus.Paused)
            {
                // The restored wrapper owns cleanup even before its first explicit resume;
                // it suppresses callbacks until the underlying strategy actually initializes.
                _strategyStartAttempted = true;
            }
            else
            {
                var start = StrategyLifecycleInterop.EvaluateStart(_strategy.Status.ToString(), _strategy.FaultReason);
                var retained = await _repository.GetRunByIdAsync(_run.RunId, ct).ConfigureAwait(false);
                // A previous host may have stopped before activation. Resume its retained
                // intent instead of appending the same requested transition and facts again.
                if (retained is not
                    {
                        LastLifecycleEvent: StrategyRunLifecycleEventType.StartRequested,
                        EndedAt: null,
                        TerminalStatus: null or StrategyRunStatus.Pending or StrategyRunStatus.Running or StrategyRunStatus.Paused
                    })
                {
                    await _repository.RecordLifecycleEventAsync(
                        StrategyLifecycleFactMapping.Attach(
                            _run.RequestStart(ActorId, "Run activation requested on the live trading engine."),
                            StrategyRunLifecycleEventType.StartRequested,
                            start),
                        StrategyRunLifecycleEventType.StartRequested,
                        ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                _strategyStartAttempted = true;
                _context.BeginDecision(ExecutionSdk.StrategyDecisionTriggers.Start, _context.CurrentTime);
                try
                {
                    await _strategy.StartAsync(_context, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested && _strategy.Status == StrategyStatus.Registered)
                {
                    // Cancellation can win before StartAsync acquires its lifecycle gate. A
                    // registered strategy has not activated, so stopping it would manufacture
                    // an invalid Registered -> Stopping cleanup failure during host shutdown.
                    _strategyStartAttempted = false;
                    throw;
                }
                if (_strategy.Status != StrategyStatus.Running)
                {
                    throw new InvalidOperationException(
                        $"Strategy '{_run.StrategyId}' returned from StartAsync with state '{_strategy.Status}'; activation requires Running.");
                }
                _strategy.Initialize(_context);
                _context.EndDecision();
                var recovering = _run.LastLifecycleEvent is StrategyRunLifecycleEventType.Activated or
                    StrategyRunLifecycleEventType.Recovered or StrategyRunLifecycleEventType.Resumed or
                    StrategyRunLifecycleEventType.Suspended;
                var activated = (recovering ? _run.Recovered(ActorId) : _run.Activated(ActorId)) with
                {
                    LastActivationId = _activationId
                };
                await _repository.RecordLifecycleEventAsync(
                    StrategyLifecycleFactMapping.Attach(
                        activated,
                        activated.LastLifecycleEvent,
                        start.NextState == nameof(StrategyStatus.Running) ? start :
                            StrategyLifecycleInterop.EvaluateWarmupCompleted(start.NextState, start.FaultReason)),
                    activated.LastLifecycleEvent,
                    ct).ConfigureAwait(false);
            }

            // Posted only once activation is retained: a launch that stops earlier starts over with
            // the capital it finds then, and posted history could not be changed to match.
            _journal?.PostOpeningCapital(_initialCapital, DateTimeOffset.UtcNow);
            await FlushRunJournalAsync().ConfigureAwait(false);
            await FlushDecisionTracesAsync().ConfigureAwait(false);
            // Retained before anything is processed, so an activation that never closes a day is
            // still known to have happened.
            CaptureObservation(LastSeenDate, captured: null, StrategyRunMonitoringTokens.ObservationOpened);

            _logger.LogInformation(
                "Live session started: run {RunId}, strategy {StrategyId} ({StrategyName}), mode {RunType}, universe [{Universe}]",
                _run.RunId, _run.StrategyId, _strategy.Name, _run.RunType, string.Join(", ", _context.Universe));

            await RunEventLoopAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stopRequested.IsCancellationRequested || engineToken.IsCancellationRequested)
        {
            // The explicit failure request is read below, including one racing loop exit.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Live session for run {RunId} failed.", _run.RunId);
            faulted = ex;
        }
        finally
        {
            // A start that threw leaves its call open; nothing placed during cleanup belongs to it.
            _context.EndDecision();
        }

        // Finalization sits outside the execution catch: a persistence failure must never
        // invoke strategy cleanup a second time or turn an unretained result into success.
        try
        {
            return await FinishAsync(faulted).ConfigureAwait(false);
        }
        finally
        {
            // Releases the journal's files so a later activation of this run can continue it. The
            // in-memory ledger stays readable for a completion requested after host suspension.
            if (_journal is { } journal)
                await journal.DisposeAsync().ConfigureAwait(false);
            await DrainObservationsAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Opens the run's double-entry journal, continuing the retained one when the run has been
    /// active before. A run that owns a paper session uses that session's durable journal instead.
    /// </summary>
    private async Task OpenRunJournalAsync(CancellationToken ct)
    {
        var recovering = _run.TerminalStatus == StrategyRunStatus.Paused || _run.LastLifecycleEvent is
            StrategyRunLifecycleEventType.Activated or StrategyRunLifecycleEventType.Recovered or
            StrategyRunLifecycleEventType.Resumed or StrategyRunLifecycleEventType.Suspended;
        // The latest event alone forgets an earlier activation once a restart has been deferred.
        _resumesRun = recovering || _run.LastActivationId is not null;
        if (_paperOrders is not null)
            return;

        _journal = await LiveRunJournal.OpenAsync(
            _ledgerJournals, _run.RunId, _run.StrategyId,
            _run.FundAccountId?.ToString("D") ?? BacktestDefaults.DefaultBrokerageAccountId,
            recovering, ct).ConfigureAwait(false);
        _context.AttachRunLedger(_journal.Ledger);
        // A run last active before activations were named still has its journal to show for it.
        _resumesRun |= _journal.Ledger.JournalEntryCount > 0;
    }

    /// <summary>
    /// Makes journaled fills durable. Not cancellable: the broker's fill has already happened. A
    /// failure fails the run, and the entries stay queued so finalization retries them.
    /// </summary>
    private Task FlushRunJournalAsync() => _journal?.FlushAsync() ?? Task.CompletedTask;

    /// <summary>
    /// Opens the capture of the strategy's decision trace, continuing what earlier activations of
    /// the run retained. Only a strategy that records decisions, on a host with a trace store, has one.
    /// </summary>
    private async Task OpenDecisionTracesAsync(CancellationToken ct)
    {
        if (_decisionTraceStore is null || _decisionTraceSource is null)
            return;

        try
        {
            _decisionTraces = await StrategyDecisionTraceCapture.OpenAsync(
                _decisionTraceStore, _run.RunId, id => OrderLinkFor(id), ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The trace explains decisions; it does not authorize or account for any. A run whose
            // trace history cannot be opened trades on without one rather than stopping with
            // positions open, and says so.
            _logger.LogWarning(ex,
                "Run {RunId} could not open its decision trace history; decisions of this activation are not retained.",
                _run.RunId);
        }
    }

    /// <summary>
    /// Retains decisions the strategy recorded since the last flush. Called after every strategy
    /// callback that can decide, so a crash loses at most the callback in hand. Not cancellable:
    /// the decision has already been taken. Never throws: the trace explains decisions and does
    /// not authorize or account for any, so no trace failure faults the run or skips its teardown.
    /// </summary>
    /// <remarks>
    /// A storage failure (<see cref="IOException"/>, <see cref="UnauthorizedAccessException"/>) is
    /// logged once and the same decisions are retried on the next flush. Any other failure (a
    /// record that cannot be serialized, a trace source that throws) would recur on every retry,
    /// so the capture is abandoned: a truncation marker naming the failure is appended when
    /// possible and nothing later is retained for this activation.
    /// </remarks>
    private async Task FlushDecisionTracesAsync()
    {
        if (_decisionTraces is not { } capture || _decisionTraceSource is null)
            return;

        try
        {
            await capture.CaptureAsync(_decisionTraceSource, CancellationToken.None).ConfigureAwait(false);
            _reportedDecisionTraceFailure = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_reportedDecisionTraceFailure)
            {
                _reportedDecisionTraceFailure = true;
                _logger.LogWarning(ex,
                    "Run {RunId} could not retain its latest decision trace lines; they are retried on the next flush.",
                    _run.RunId);
            }
        }
        catch (Exception ex)
        {
            _decisionTraces = null;
            _logger.LogWarning(ex,
                "Run {RunId} stopped retaining its decision trace after an unexpected {ExceptionType}; later decisions of this activation are not retained.",
                _run.RunId,
                ex.GetType().Name);
            try
            {
                await capture.AbandonAsync(
                    $"the host could not retain a decision ({ex.GetType().Name})", CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception markerFailure)
            {
                _logger.LogWarning(markerFailure,
                    "Run {RunId} could not mark its decision trace as stopped; the retained history ends without a marker.",
                    _run.RunId);
            }
        }
    }

    private async Task RunEventLoopAsync(CancellationToken ct)
    {
        using var loopStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var loopToken = loopStop.Token;
        await using var events = _feed
            .SubscribeAsync(_context.Universe, loopToken)
            .GetAsyncEnumerator(loopToken);
        Task<bool>? moveNext = null;
        Task<bool>? fillReady = null;
        var fillChannelCompleted = false;
        try
        {
            while (!loopToken.IsCancellationRequested && _strategy.Status != StrategyStatus.Stopped)
            {
                moveNext ??= events.MoveNextAsync().AsTask();
                // Track the pending wait across iterations: the fill channel is
                // SingleReader, so only one WaitToReadAsync may ever be in flight.
                if (!fillChannelCompleted)
                {
                    fillReady ??= _fillReports.Reader.WaitToReadAsync(loopToken).AsTask();
                }

                if (fillReady is null)
                {
                    await moveNext.ConfigureAwait(false);
                }
                else
                {
                    await Task.WhenAny(moveNext, fillReady).ConfigureAwait(false);
                    if (fillReady.IsCompleted)
                    {
                        fillChannelCompleted = !await fillReady.ConfigureAwait(false);
                        fillReady = null;
                        while (_fillReports.Reader.TryRead(out var report))
                        {
                            HandleExecutionReport(report);
                            await FlushRunJournalAsync().ConfigureAwait(false);
                        }

                        await FlushDecisionTracesAsync().ConfigureAwait(false);
                    }
                }

                if (!moveNext.IsCompleted)
                {
                    continue;
                }

                var hasEvent = await moveNext.ConfigureAwait(false);
                moveNext = null;
                if (!hasEvent)
                {
                    break;
                }

                await ProcessMarketEventAsync(events.Current, loopToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // A directly hosted session owns its inbox. Engine-hosted sessions keep admission
            // open until FinishAsync closes and drains the engine's delivery worker.
            if (_closeReportAdmission is null)
            {
                _fillReports.Writer.TryComplete();
            }

            // A fill callback can fail while the market-feed advance is still pending. Cancel
            // this loop's owned token before awaiting that advance so the original fill failure
            // reaches ExecuteAsync and is retained instead of hanging behind an idle feed.
            try
            {
                await loopStop.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Live session {RunId} event-loop cancellation callback failed.", _run.RunId);
            }

            // The enumerator cannot be disposed while a MoveNextAsync is still pending;
            // cancellation flows into the feed subscription, so the pending advance
            // completes (or faults) promptly once the linked token fires.
            if (moveNext is not null)
            {
                try
                {
                    await moveNext.ConfigureAwait(false);
                }
                catch
                {
                    // Cancellation/teardown of the pending advance is expected here.
                }
            }

            if (fillReady is not null)
            {
                try
                {
                    await fillReady.ConfigureAwait(false);
                }
                catch
                {
                    // Cancellation of the pending fill wait is expected here.
                }
            }
        }
    }

    private async Task ProcessMarketEventAsync(LiveMarketEvent evt, CancellationToken ct)
    {
        if (_strategy.Status != StrategyStatus.Running)
        {
            return;
        }

        NoteMarketEvent(evt.Timestamp);

        var eventDate = DateOnly.FromDateTime(evt.Timestamp.UtcDateTime);
        if (_currentDate is { } currentDate && eventDate > currentDate)
        {
            _currentDate = null;
            var closed = CloseDay(currentDate);
            CaptureObservation(currentDate, closed, StrategyRunMonitoringTokens.ObservationDayClose);
        }

        _currentDate ??= eventDate;
        if (eventDate > _currentDate.Value)
        {
            _currentDate = eventDate;
        }

        _context.Advance(evt.Timestamp);

        if (Volatile.Read(ref _outboundOrderAdmissionClosed) != 0)
        {
            return;
        }

        // Pause gates market-event processing but never fill processing: fills belong to
        // orders that already reached the broker and the strategy state must stay coherent.
        if (_strategy.Status != StrategyStatus.Running)
        {
            return;
        }

        _context.BeginMarketEvent(evt.Symbol, evt.Timestamp, evt.Payload);
        _context.BeginMarketEventDecision(evt);
        try
        {
            switch (evt.Payload)
            {
                case Trade trade:
                    _strategy.OnTrade(trade, _context);
                    break;
                case BboQuotePayload quote:
                    _strategy.OnQuote(quote, _context);
                    break;
                case HistoricalBar bar:
                    _strategy.OnBar(bar, _context);
                    break;
                case LOBSnapshot orderBook:
                    _strategy.OnOrderBook(orderBook, _context);
                    break;
                default:
                    return;
            }
        }
        finally
        {
            _context.EndMarketEvent();
            _context.EndDecision();
        }

        await RouteQueuedOrdersAsync(ct).ConfigureAwait(false);
        await FlushDecisionTracesAsync().ConfigureAwait(false);
    }

    private LivePortfolioObservation CloseDay(DateOnly date)
    {
        if (_strategy.Status == StrategyStatus.Running)
        {
            _context.BeginDecision(ExecutionSdk.StrategyDecisionTriggers.DayEnd, _context.CurrentTime);
            try
            {
                _strategy.OnDayEnd(date, _context);
            }
            finally
            {
                _context.EndDecision();
            }
        }

        SyncRunFinancing();
        var observation = CapturePortfolio();
        _metrics.RecordDayEnd(
            date,
            observation.Cash,
            observation.Equity,
            observation.Positions,
            observation.Accounts,
            observation.AccountingEvidence);
        return observation;
    }

    private LivePortfolioObservation CapturePortfolio()
    {
        if (_book is null)
            return _context.CapturePortfolioObservation();

        var valuation = _book.Value(_context.GetLastPrice);
        return new(valuation.Cash, valuation.Equity, valuation.Positions, valuation.Accounts, null);
    }

    /// <summary>
    /// Records the financing charges retained on the run's own paper session. Only a run that owns
    /// its session has charges that are its own; a charge on a shared account cannot be allocated
    /// to one run, so other runs leave financing unmeasured. The session's own cash already pays
    /// each charge, so the observed equity includes it; a run book pays it from the book's cash.
    /// </summary>
    private void SyncRunFinancing()
    {
        if (_paperOrders is not { } paper)
            return;

        var charges = paper.Sessions.GetSessionFinancingCharges(paper.Authority.PaperSessionId);
        if (charges is null)
        {
            // The session is not loaded, so charges since the last read cannot be ruled out.
            _financingMeasured = false;
            return;
        }

        foreach (var charge in charges)
        {
            if (!_bookedFinancingCharges.Add(charge.SourceEventId))
                continue;
            _book?.ApplyFinancingCharge(charge.Amount);
            _runFinancingCharges += charge.Amount;
            _metrics.RecordFinancingCharge(charge.OccurredAt, charge.Amount, charge.AccountId);
        }

        _financingMeasured = true;
    }

    private async Task RouteQueuedOrdersAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _outboundOrderAdmissionClosed) != 0)
        {
            return;
        }

        RetireDeclinedEscalations();

        // Orders cancelled while still queued never reached the gateway, so this is the only point
        // at which a strategy holding the symbol can learn they are dead.
        foreach (var locallyCancelledOrderId in _context.DrainLocallyCancelledOrders())
        {
            NotifyOrderTerminated(locallyCancelledOrderId, LiveOrderOutcome.Cancelled);
        }

        foreach (var cancelledOrderId in _context.DrainPendingCancellations())
        {
            if (!_clientIdsByOrderId.TryGetValue(cancelledOrderId, out var clientOrderId))
            {
                continue;
            }

            // Whether this cancellation will produce an execution report is decided before it is
            // attempted: an order still parked for governed approval has no broker order to
            // cancel, so the OMS withdraws the escalation and completes it locally and silently.
            var wasParked = _parkedClientOrderIds.Contains(clientOrderId);

            try
            {
                var cancellation = await _orderManager.CancelOrderAsync(clientOrderId, ct).ConfigureAwait(false);

                if (cancellation.Success
                    && cancellation.OrderState?.Status is ExecutionSdk.OrderStatus.Cancelled)
                {
                    if (wasParked)
                    {
                        // The only case with no report to follow, so this is the one place the
                        // strategy can learn the order is dead and the only place its mappings can
                        // be retired without losing anything.
                        NotifyOrderTerminated(cancelledOrderId, LiveOrderOutcome.Cancelled);
                        ForgetOrder(clientOrderId, cancelledOrderId);
                    }

                    // A gateway cancellation is reported. Its report may also carry a fill that
                    // raced the cancel, and it is queued rather than applied here, so retiring the
                    // mappings now would leave HandleExecutionReport unable to attribute that fill
                    // -- the run's metrics and the strategy's owned quantity would then disagree
                    // with the portfolio. The report retires them instead.
                }
                else if (!cancellation.Success)
                {
                    // The order is still working and nothing has been withdrawn. The strategy has
                    // already marked it cancel-requested, so its own sweeps will skip it from here
                    // on: without another attempt an unwanted order would stay live until it
                    // filled. Requeued for a bounded number of passes rather than indefinitely,
                    // so a permanently unreachable gateway cannot spin.
                    RequeueCancellation(cancelledOrderId, clientOrderId, cancellation.ErrorMessage);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "Run {RunId} could not cancel order {ClientOrderId}.", _run.RunId, clientOrderId);
                RequeueCancellation(cancelledOrderId, clientOrderId, ex.Message);
            }
        }

        foreach (var order in _context.DrainPendingOrders())
        {
            if (Volatile.Read(ref _outboundOrderAdmissionClosed) != 0)
            {
                break;
            }

            ExecutionSdk.ExecutionReport? synchronousFill = null;
            var clientOrderId = $"{_clientOrderIdPrefix}{order.OrderId:N}";
            var request = MapOrder(order, clientOrderId);
            _ordersByClientId[clientOrderId] = order;
            _clientIdsByOrderId[order.OrderId] = clientOrderId;
            _admittedFillQuantities[clientOrderId] = 0m;
            _workingOrders[clientOrderId] = new Promotions.StrategyRunWorkingOrder(
                clientOrderId, order.Symbol, order.Quantity, order.LimitPrice);
            _ordersPlaced++;

            try
            {
                var result = _paperOrders is { } paper
                    ? await ((ExecutionSdk.IOrderIntentSubmitter)_orderManager).SubmitIntentAsync(
                        new ExecutionSdk.OrderIntent(order.OrderId, paper.TenantId, paper.CompanyId, paper.AccountId,
                            ActorId, request, paper.Authority), ct).ConfigureAwait(false)
                    : await SubmitRunOrderAsync(request, ct).ConfigureAwait(false);
                if (result.IntentStatus is ExecutionSdk.OrderIntentStatus.ReconciliationRequired or
                        ExecutionSdk.OrderIntentStatus.Conflict)
                    throw new InvalidOperationException(result.ErrorMessage ?? "The strategy order requires reconciliation.");

                if (result.RequiresApproval)
                {
                    // Parked for governed approval, not rejected: the order can still be
                    // released later, and its execution report will carry this client
                    // order id. Keep the mapping alive so the run receives the fill, and
                    // remember the park so a decline — which produces no report at all —
                    // still retires it.
                    _parkedClientOrderIds.Add(clientOrderId);
                    _logger.LogInformation(
                        "Run {RunId} order {ClientOrderId} for {Symbol} is parked for governed risk approval ({EscalationId})",
                        _run.RunId, clientOrderId, order.Symbol, result.EscalationId ?? "unknown");
                }
                else if (!result.Success)
                {
                    _logger.LogWarning(
                        "Run {RunId} order {ClientOrderId} for {Symbol} was rejected: {Reason}",
                        _run.RunId, clientOrderId, order.Symbol, result.ErrorMessage ?? "no reason given");

                    // A synchronous rejection never enters the report stream, so this is the only
                    // point at which a strategy holding the symbol can learn the order is dead.
                    _ordersRefused++;
                    NotifyOrderTerminated(order.OrderId, LiveOrderOutcome.Rejected);
                    ForgetOrder(clientOrderId, order.OrderId);
                }
                else if (_useSynchronousFillFallback
                         && result.OrderState is { FilledQuantity: > 0m } state)
                {
                    // Without an OMS report pump (e.g. a stub order manager in tests), the
                    // synchronous fill on the placement result is the only fill signal. This
                    // method already runs on the sole session event loop, so writing to the
                    // bounded channel that only this loop drains would self-deadlock once full.
                    synchronousFill = new ExecutionSdk.ExecutionReport
                    {
                        OrderId = state.OrderId,
                        ClientOrderId = state.OrderId,
                        ReportType = state.Status == ExecutionSdk.OrderStatus.Filled
                            ? ExecutionSdk.ExecutionReportType.Fill
                            : ExecutionSdk.ExecutionReportType.PartialFill,
                        Symbol = state.Symbol,
                        Side = state.Side,
                        OrderStatus = state.Status,
                        OrderQuantity = state.Quantity,
                        FilledQuantity = state.FilledQuantity,
                        FillPrice = state.AverageFillPrice,
                        Timestamp = state.LastUpdatedAt ?? DateTimeOffset.UtcNow,
                        // Carried from the tracked state so this fallback path books the same
                        // par-scaled cash flow the OMS-stamped report stream would deliver.
                        UsesFaceValuePercentageOfPar = state.UsesFaceValuePercentageOfPar,
                        // Likewise the contract multiplier, so a multiplied contract's cash flow
                        // matches what the paper book moved.
                        LotMultiplier = state.ContractMultiplier != 1m ? state.ContractMultiplier : null
                    };
                }
            }
            catch (OrderManagementSystem.ExecutionReportDeliveryException)
            {
                // The venue accepted a fill but authoritative strategy delivery could not be
                // durably accounted. This is a run failure, not an ordinary submit rejection.
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && _paperOrders is null)
            {
                _logger.LogError(ex,
                    "Run {RunId} order {ClientOrderId} for {Symbol} could not be submitted.",
                    _run.RunId, clientOrderId, order.Symbol);

                // Same reasoning as the rejection path: the mapping is being dropped, so no later
                // report can release a strategy's marker for this order.
                _ordersRefused++;
                NotifyOrderTerminated(order.OrderId, LiveOrderOutcome.SubmissionFailed);
                ForgetOrder(clientOrderId, order.OrderId);
            }

            // Keep fill-contract failures outside the submission catch above. A fractional or
            // otherwise invalid broker fill must fail the run, not be logged as a submit error and
            // silently discarded.
            if (synchronousFill is not null)
            {
                HandleExecutionReport(synchronousFill);
                await FlushRunJournalAsync().ConfigureAwait(false);
            }
        }
    }

    private void HandleExecutionReport(ExecutionSdk.ExecutionReport report)
    {
        var clientOrderId = report.ClientOrderId ?? report.OrderId;
        if (string.IsNullOrEmpty(clientOrderId) || !_ordersByClientId.TryGetValue(clientOrderId, out var order))
        {
            JournalUntrackedFill(report, clientOrderId);
            return;
        }

        if (report.OrderStatus is ExecutionSdk.OrderStatus.Filled or ExecutionSdk.OrderStatus.PartiallyFilled
            && report.FilledQuantity > 0m)
        {
            if (report.FillPrice is not { } fillPrice)
            {
                // The execution price is the venue's to state. Substituting the last market
                // price, the limit price, or zero would book strategy P&L the portfolio ledger
                // never recorded — it books nothing for a fill report without a price — so the
                // two would drift apart with no evidence of why. Book nothing here either.
                _logger.LogWarning(
                    "Run {RunId} order {ClientOrderId} for {Symbol}: {Status} report for quantity {FilledQuantity} " +
                    "carries no fill price; no strategy fill was booked for it.",
                    _run.RunId, clientOrderId, report.Symbol, report.OrderStatus, report.FilledQuantity);
            }
            else
            {
                if (fillPrice <= 0m)
                {
                    throw new InvalidOperationException(
                        $"Execution fill for order '{report.OrderId}' has non-positive price {fillPrice}; "
                        + "the portfolio ledger rejects such a fill, so the live run failed closed.");
                }

                var signedQuantity = ConvertToBacktestFillQuantity(report);
                var valueFactor = LiveRunMetricsTracker.ValueFactor(
                    report.UsesFaceValuePercentageOfPar, report.LotMultiplier ?? 1m);
                var fill = new FillEvent(
                    // Derived from the report when the OMS did not stamp it, so a redelivered
                    // report keeps its identity and cannot be journaled twice.
                    FillId: report.AccountingFillId ?? PaperSessionFillRecord.ComputeCanonicalFillId(report),
                    OrderId: order.OrderId,
                    Symbol: report.Symbol,
                    FilledQuantity: signedQuantity,
                    FillPrice: fillPrice,
                    Commission: report.Commission ?? 0m,
                    FilledAt: report.Timestamp,
                    AccountId: order.AccountId)
                {
                    ObservedCosts = new(Math.Abs((decimal)signedQuantity) * (fillPrice * valueFactor), report.Commission.HasValue)
                };

                // The report's OMS-stamped sizing classification and lot multiplier ride along so a
                // fixed-income fill (face value at percent-of-par) books its par-scaled cash flow and
                // a multiplied contract books the same cash the paper portfolio moved.
                _metrics.RecordFill(
                    fill,
                    report.Timestamp,
                    report.UsesFaceValuePercentageOfPar,
                    report.LotMultiplier ?? 1m);
                _book?.ApplyFill(fill, valueFactor);
                _journal?.PostFill(fill.FillId, order.OrderId, report, valueFactor);
                if (_strategy.Status != StrategyStatus.Stopped)
                {
                    _context.BeginDecision(ExecutionSdk.StrategyDecisionTriggers.OrderFill, report.Timestamp, report.Symbol);
                    try
                    {
                        _strategy.OnOrderFill(fill, _context);
                    }
                    finally
                    {
                        _context.EndDecision();
                    }
                }
            }
        }

        if (ExecutionSdk.OrderStatusFacts.IsTerminal(report.OrderStatus))
        {
            // A strategy that blocks a symbol while its order works needs the terminal outcome to
            // unblock it; a fill already reaches it through OnOrderFill, so only the non-filling
            // endings are reported.
            if (report.OrderStatus is not ExecutionSdk.OrderStatus.Filled)
            {
                if (report.OrderStatus is ExecutionSdk.OrderStatus.Rejected)
                    _ordersRefused++;
                NotifyOrderTerminated(order.OrderId, report.OrderStatus switch
                {
                    ExecutionSdk.OrderStatus.Rejected => LiveOrderOutcome.Rejected,
                    ExecutionSdk.OrderStatus.Expired => LiveOrderOutcome.Expired,
                    _ => LiveOrderOutcome.Cancelled
                });
            }

            ForgetOrder(clientOrderId, order.OrderId);
        }
    }

    /// <summary>
    /// Journals a fill for one of this run's orders that this activation is not tracking: an order
    /// placed before a host restart, or one already retired. The strategy and the metrics do not
    /// see it, but the broker executed it for this run, so its journal must.
    /// </summary>
    private void JournalUntrackedFill(ExecutionSdk.ExecutionReport report, string? clientOrderId)
    {
        if (_journal is null
            || report.OrderStatus is not (ExecutionSdk.OrderStatus.Filled or ExecutionSdk.OrderStatus.PartiallyFilled)
            || report.FilledQuantity <= 0m || report.FillPrice is not > 0m
            || !TryParseRunId(clientOrderId, out var runId)
            || !string.Equals(runId, _run.RunId, StringComparison.Ordinal))
        {
            return;
        }

        var posted = _journal.PostFill(
            report.AccountingFillId ?? PaperSessionFillRecord.ComputeCanonicalFillId(report),
            orderId: null,
            report,
            LiveRunMetricsTracker.ValueFactor(report.UsesFaceValuePercentageOfPar, report.LotMultiplier ?? 1m),
            untracked: true);
        if (posted)
        {
            _logger.LogWarning(
                "Run {RunId} journaled a fill for order {ClientOrderId} that this activation is not tracking; "
                + "its strategy and metrics do not include it.",
                _run.RunId, clientOrderId);
        }
    }

    /// <summary>
    /// Puts a cancellation that did not take back on the queue, up to
    /// <see cref="MaxCancellationAttempts"/> times.
    /// </summary>
    private void RequeueCancellation(Guid orderId, string clientOrderId, string? reason)
    {
        _cancellationAttempts.TryGetValue(orderId, out var attempts);
        attempts++;
        if (attempts >= MaxCancellationAttempts)
        {
            _cancellationAttempts.Remove(orderId);
            _logger.LogWarning(
                "Run {RunId} gave up cancelling order {ClientOrderId} after {Attempts} attempts: {Reason}. The "
                + "order may still be working at the broker.",
                _run.RunId, clientOrderId, attempts, reason ?? "no reason given");
            return;
        }

        _cancellationAttempts[orderId] = attempts;
        _logger.LogInformation(
            "Run {RunId} could not cancel order {ClientOrderId} ({Reason}); retrying on the next routing pass.",
            _run.RunId, clientOrderId, reason ?? "no reason given");
        _context.CancelOrder(orderId);
    }

    /// <summary>
    /// Tells a strategy that tracks its own working orders that one of them ended without a
    /// completing fill. Strategies that do not implement the seam are unaffected.
    /// </summary>
    private void NotifyOrderTerminated(Guid orderId, LiveOrderOutcome outcome)
    {
        if (_strategy is not ILiveOrderOutcomeObserver observer)
        {
            return;
        }

        _context.BeginDecision(ExecutionSdk.StrategyDecisionTriggers.OrderTerminated, _context.CurrentTime);
        try
        {
            observer.OnOrderTerminated(orderId, outcome);
        }
        catch (Exception ex)
        {
            // A strategy fault while releasing its own bookkeeping must not abort the report loop:
            // the remaining reports still have to be applied to metrics and position state.
            _logger.LogWarning(
                ex,
                "Run {RunId} strategy faulted handling the terminal outcome {Outcome} for order {OrderId}.",
                _run.RunId, outcome, orderId);
        }
        finally
        {
            _context.EndDecision();
        }
    }

    /// <summary>
    /// The shared execution contract represents broker quantities as decimal, while the retained
    /// Backtesting SDK <see cref="FillEvent"/> contract is whole-unit <see cref="long"/>. This is
    /// the true narrowing boundary: fractional or out-of-range live fills fail the run explicitly
    /// instead of being truncated into a different economic event.
    /// </summary>
    private static long ConvertToBacktestFillQuantity(ExecutionSdk.ExecutionReport report)
    {
        var quantity = report.FilledQuantity;
        if (quantity != decimal.Truncate(quantity))
        {
            throw new InvalidOperationException(
                $"Execution fill for order '{report.OrderId}' has fractional quantity {quantity}; "
                + "the strategy FillEvent contract supports whole units only, so the live run failed closed.");
        }

        if (quantity > long.MaxValue)
        {
            throw new InvalidOperationException(
                $"Execution fill for order '{report.OrderId}' has quantity {quantity}, which exceeds "
                + "the strategy FillEvent whole-unit range; the live run failed closed.");
        }

        var unsignedQuantity = decimal.ToInt64(quantity);
        return report.Side == ExecutionSdk.OrderSide.Sell ? -unsignedQuantity : unsignedQuantity;
    }

    private void ForgetOrder(string clientOrderId, Guid orderId)
    {
        _ordersByClientId.Remove(clientOrderId);
        _clientIdsByOrderId.Remove(orderId);
        _parkedClientOrderIds.Remove(clientOrderId);
        _cancellationAttempts.Remove(orderId);
        _admittedFillQuantities.TryRemove(clientOrderId, out _);
        _workingOrders.TryRemove(clientOrderId, out _);
    }

    /// <summary>
    /// The run's own holdings and working orders for its capital budget, or null when the run has
    /// no book of its own fills from a flat start (a recovered or restored run, or a run observing a
    /// scoped account): its holdings are then not the run's alone, or not all known. Thread-safe.
    /// </summary>
    internal Promotions.StrategyRunExposureSnapshot? CaptureExposure() =>
        _context.RunBook is { } book
            ? new Promotions.StrategyRunExposureSnapshot(book.SnapshotHoldings(), _workingOrders.Values.ToArray())
            : null;

    /// <summary>
    /// Waits until every fill the order manager has already accepted for this run's orders has
    /// been admitted by the engine into this run's delivery path. An operator stop calls this after
    /// closing outbound admission, and a self-finishing session calls it from finalization, in both
    /// cases before report admission closes, so a fill that is between OMS acceptance (and its
    /// accounting handoff) and engine admission is applied to the run instead of being rejected as
    /// undeliverable. An admitted fill is always delivered to the session before its inbox
    /// completes. Fills the venue has not yet produced are not waited for.
    /// </summary>
    /// <returns>
    /// True when no accepted fill remains unadmitted; false when the wait ended at
    /// <paramref name="timeout"/>, because report admission already closed, or because the run
    /// is failing.
    /// </returns>
    internal async Task<bool> WaitForAcceptedFillDeliveryAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        if (_useSynchronousFillFallback)
        {
            // Without an OMS report pump every fill is applied synchronously on placement.
            return true;
        }

        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            if (!HasUnadmittedAcceptedFills())
            {
                return true;
            }

            bool failing;
            lock (_stopSync)
            {
                failing = _requestedFailure is not null;
            }

            if (failing || Volatile.Read(ref _reportAdmissionClosed) != 0 || elapsed.Elapsed >= timeout)
            {
                return false;
            }

            await Task.Delay(AcceptedFillDrainPollInterval, ct).ConfigureAwait(false);
        }
    }

    private bool HasUnadmittedAcceptedFills()
    {
        foreach (var (clientOrderId, admitted) in _admittedFillQuantities)
        {
            if (_orderManager.GetOrder(clientOrderId) is { } accepted && accepted.FilledQuantity > admitted)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A session that finishes on its own (its feed ended or the run failed) waits, bounded by
    /// the engine's drain timeout, for fills the OMS already accepted to be admitted before it
    /// closes report admission, as an operator stop does. Host shutdown suspends the run instead
    /// and has already closed admission; a stop that drained first or a delivery failure also
    /// leaves nothing to wait for.
    /// </summary>
    private async Task WaitForAcceptedFillsBeforeSelfFinishAsync()
    {
        bool suspending;
        bool failing;
        lock (_stopSync)
        {
            suspending = !_completeRunOnExit;
            failing = _requestedFailure is not null;
        }

        if (suspending
            || failing
            || _useSynchronousFillFallback
            || _acceptedFillDrainTimeout <= TimeSpan.Zero
            || Volatile.Read(ref _reportAdmissionClosed) != 0)
        {
            return;
        }

        try
        {
            if (!HasUnadmittedAcceptedFills())
            {
                return;
            }

            _logger.LogInformation(
                "Run {RunId} finished with OMS-accepted fills not yet admitted to its session; waiting up to {Timeout} before closing report admission.",
                _run.RunId,
                _acceptedFillDrainTimeout);
            if (!await WaitForAcceptedFillDeliveryAsync(_acceptedFillDrainTimeout, CancellationToken.None).ConfigureAwait(false))
            {
                _logger.LogWarning(
                    "Run {RunId} closed report admission before every OMS-accepted fill was admitted to its session (drain timeout {Timeout}).",
                    _run.RunId,
                    _acceptedFillDrainTimeout);
            }
        }
        catch (Exception ex)
        {
            // The drain only narrows the undeliverable window; finalization must still run.
            _logger.LogWarning(ex, "Run {RunId} could not check OMS-accepted fills before closing report admission.", _run.RunId);
        }
    }

    /// <summary>
    /// Drops bookkeeping for parked orders whose governed approval was declined. Only a
    /// released escalation re-enters the report stream; a declined one is terminal and
    /// silent, so without this the run would hold its order mapping for the whole session.
    /// </summary>
    private void RetireDeclinedEscalations()
    {
        if (_parkedClientOrderIds.Count == 0)
        {
            return;
        }

        foreach (var clientOrderId in _parkedClientOrderIds.ToArray())
        {
            if (!_orderManager.WasRiskApprovalDeclined(clientOrderId))
            {
                continue;
            }

            _logger.LogInformation(
                "Run {RunId} order {ClientOrderId} was declined for governed risk approval; retiring its tracking.",
                _run.RunId, clientOrderId);

            if (_ordersByClientId.TryGetValue(clientOrderId, out var order))
            {
                _ordersRefused++;
                NotifyOrderTerminated(order.OrderId, LiveOrderOutcome.ApprovalDeclined);
                ForgetOrder(clientOrderId, order.OrderId);
            }
            else
            {
                _parkedClientOrderIds.Remove(clientOrderId);
            }
        }
    }

    /// <summary>
    /// Submits a strategy order under the run's typed authority: the run id and the run's retained
    /// fund account, which the OMS checks against the run's live promotion. A run without a fund
    /// account (paper only; live runs are refused one at launch) keeps the untyped path.
    /// </summary>
    private Task<ExecutionSdk.OrderResult> SubmitRunOrderAsync(ExecutionSdk.OrderRequest request, CancellationToken ct)
    {
        if (_run.FundAccountId is not { } fundAccountId || fundAccountId == Guid.Empty)
            return _orderManager.PlaceOrderAsync(request, ct);

        var grant = new ExecutionSdk.ExecutionAccountGrant(
            fundAccountId, ActorId, ExecutionSdk.ExecutionAccountGrantSources.StrategyRun, DateTimeOffset.UtcNow);
        var authority = ExecutionSdk.OrderSubmissionAuthority.ForStrategyRun(ActorId, grant, _run.RunId, _run.StrategyArtifactId);
        return _orderManager.SubmitAsync(new ExecutionSdk.OrderSubmitCommand(request, authority), ct);
    }

    private ExecutionSdk.OrderRequest MapOrder(Order order, string clientOrderId) => new()
    {
        Symbol = order.Symbol,
        Side = order.Quantity > 0 ? ExecutionSdk.OrderSide.Buy : ExecutionSdk.OrderSide.Sell,
        Type = order.Type switch
        {
            OrderType.Limit => ExecutionSdk.OrderType.Limit,
            OrderType.StopMarket => ExecutionSdk.OrderType.StopMarket,
            OrderType.StopLimit => ExecutionSdk.OrderType.StopLimit,
            _ => ExecutionSdk.OrderType.Market
        },
        Quantity = Math.Abs(order.Quantity),
        LimitPrice = order.LimitPrice,
        StopPrice = order.StopPrice,
        TimeInForce = order.TimeInForce switch
        {
            TimeInForce.GoodTilCancelled => ExecutionSdk.TimeInForce.GoodTilCancelled,
            TimeInForce.ImmediateOrCancel => ExecutionSdk.TimeInForce.ImmediateOrCancel,
            TimeInForce.FillOrKill => ExecutionSdk.TimeInForce.FillOrKill,
            _ => ExecutionSdk.TimeInForce.Day
        },
        ClientOrderId = clientOrderId,
        StrategyId = _run.StrategyId,
        FundAccountId = _run.FundAccountId,
        Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["actor"] = ActorId,
            ["runId"] = _run.RunId,
            ["correlationId"] = _run.RunId
        },
        DecisionReference = _context.TakeDecisionReference(order.OrderId),
        StrategyDecision = _context.TakeDecision(order.OrderId),
        SizingExplanation = _context.TakeSizingExplanation(order.OrderId)
    };

    private async Task<VerifiedOperationOutcome?> FinishAsync(Exception? faulted)
    {
        var canBuildMetrics = faulted is null;
        StrategyTransitionDto? stopCompleted = null;
        CloseOutboundOrderAdmission();
        if (_closeReportAdmission is not null)
        {
            await WaitForAcceptedFillsBeforeSelfFinishAsync().ConfigureAwait(false);
        }

        try
        {
            _closeReportAdmission?.Invoke();
        }
        catch (Exception ex)
        {
            faulted = CombineFailures(faulted, ex);
            CompleteExecutionReportAdmission();
        }

        if (_closeReportAdmission is null)
        {
            CompleteExecutionReportAdmission();
        }

        // Drain any fills that raced session shutdown so metrics stay complete.
        await foreach (var report in _fillReports.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            try
            {
                HandleExecutionReport(report);
            }
            catch (Exception ex)
            {
                canBuildMetrics = false;
                faulted = CombineFailures(faulted, ex);
            }
        }

        try
        {
            await FlushRunJournalAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            canBuildMetrics = false;
            faulted = CombineFailures(faulted, ex);
        }

        if (_lifecycleControlGate is { } controlGate)
        {
            // Closing report admission also closes lifecycle control admission in the engine.
            // An admitted resume must finish initialization and its retained transition before
            // OnFinished/Stop run, including when a finite feed ends during warmup.
            await controlGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            controlGate.Release();
        }

        Exception? deliveryFailure;
        lock (_stopSync)
        {
            deliveryFailure = _requestedFailure;
        }
        if (deliveryFailure is not null)
        {
            canBuildMetrics = false;
            faulted = CombineFailures(faulted, deliveryFailure);
        }

        // Keep one disposition through callbacks and persistence. An operator intent
        // arriving after this host-only snapshot joins CompleteSuspendedRunAsync instead.
        var completeRun = _completeRunOnExit;

        var closingDate = LastSeenDate;
        LivePortfolioObservation? closing = null;
        if (_currentDate is { } lastDay)
        {
            _currentDate = null;
            closingDate = lastDay;
            try
            {
                closing = CloseDay(lastDay);
            }
            catch (Exception ex)
            {
                faulted = CombineFailures(faulted, ex);
            }
        }

        if (_strategyStartAttempted)
        {
            try
            {
                _strategy.OnFinished(_context);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Run {RunId} strategy OnFinished callback failed.", _run.RunId);
                faulted = CombineFailures(faulted, ex);
            }
        }

        // Day-end and finishing callbacks can still decide; whatever they recorded is retained
        // before the run's terminal state is.
        await FlushDecisionTracesAsync().ConfigureAwait(false);

        var strategyNeedsCleanup = _strategyStartAttempted && _strategy.Status != StrategyStatus.Stopped;
        bool retainUnstartedStopIntent;
        lock (_stopSync)
        {
            retainUnstartedStopIntent = !_strategyStartAttempted && _completionRequested;
        }
        if (strategyNeedsCleanup || retainUnstartedStopIntent)
        {
            try
            {
                // An operator can stop the run before strategy activation. Retain that run
                // intent without asking the kernel to stop a still-Registered strategy.
                var stop = strategyNeedsCleanup
                    ? StrategyLifecycleInterop.EvaluateStop(_strategy.Status.ToString(), _strategy.FaultReason)
                    : null;
                try
                {
                    var current = await _repository.GetRunByIdAsync(_run.RunId, CancellationToken.None).ConfigureAwait(false) ?? _run;
                    if ((completeRun || faulted is not null) &&
                        current.LastLifecycleEvent != StrategyRunLifecycleEventType.StopRequested &&
                        (stop is { IsValid: true } || retainUnstartedStopIntent))
                    {
                        var requested = current.RequestStop(ActorId, "Live session shutdown requested.");
                        await _repository.RecordLifecycleEventAsync(
                            stop is { IsValid: true }
                                ? StrategyLifecycleFactMapping.Attach(requested, StrategyRunLifecycleEventType.StopRequested, stop)
                                : requested,
                            StrategyRunLifecycleEventType.StopRequested,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    try
                    {
                        // An operator can retain the same stop intent after our read. Joining
                        // that open intent must not manufacture a session cleanup failure.
                        var retained = await _repository.GetRunByIdAsync(_run.RunId, CancellationToken.None).ConfigureAwait(false);
                        if (retained is not { LastLifecycleEvent: StrategyRunLifecycleEventType.StopRequested, EndedAt: null } ||
                            retained.TerminalStatus is StrategyRunStatus.Failed or StrategyRunStatus.Cancelled)
                        {
                            faulted = CombineFailures(faulted, ex);
                        }
                    }
                    catch (Exception verificationException)
                    {
                        faulted = CombineFailures(faulted, new AggregateException(ex, verificationException));
                    }
                }

                if (strategyNeedsCleanup)
                {
                    await _strategy.StopAsync(CancellationToken.None).ConfigureAwait(false);
                    if (_strategy.Status != StrategyStatus.Stopped)
                    {
                        throw new InvalidOperationException(
                            $"Strategy '{_run.StrategyId}' returned from StopAsync with state '{_strategy.Status}'; " +
                            "session cleanup requires Stopped.");
                    }

                    if (stop is { IsValid: true })
                    {
                        stopCompleted = StrategyLifecycleInterop.EvaluateStopCompleted(stop.NextState, stop.FaultReason);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Run {RunId} strategy stop failed during session teardown.", _run.RunId);
                faulted = CombineFailures(faulted, ex);
            }
        }

        // Only when the run is actually ending. A host shutdown calls RequestStop with
        // completeRun: false precisely so the run can be resumed, and denying its parked
        // orders there would durably discard live approvals and trade intentions on every
        // deployment.
        if (completeRun || faulted is not null)
        {
            // An escalation that survives teardown can still route an order into a run that
            // no longer exists, whose fills reach no session. If any withdrawal fails the
            // run is not cleanly complete, and must not be recorded as if it were.
            var unwithdrawn = await WithdrawParkedOrdersAsync().ConfigureAwait(false);
            if (unwithdrawn > 0)
            {
                faulted = CombineFailures(faulted, new InvalidOperationException(
                    $"{unwithdrawn} governed risk escalation(s) could not be withdrawn as the run ended; "
                    + "an approval could still route an order this run cannot receive."));
            }
        }

        lock (_stopSync)
        {
            if (_requestedFailure is not null && !ReferenceEquals(deliveryFailure, _requestedFailure))
            {
                canBuildMetrics = false;
                faulted = CombineFailures(faulted, _requestedFailure);
            }
        }

        BacktestResult? metrics = null;
        if (canBuildMetrics && (completeRun || faulted is not null))
        {
            try
            {
                metrics = BuildMetrics();
            }
            catch (Exception ex)
            {
                faulted = CombineFailures(faulted, ex);
            }
        }

        // Only an activation that ended in order leaves figures the next one can be read after.
        // Captured before the run's paper session closes, while its account can still be read.
        if (_strategyStartAttempted)
        {
            CaptureObservation(closingDate, closing, faulted is null
                ? StrategyRunMonitoringTokens.ObservationEnded
                : StrategyRunMonitoringTokens.ObservationFailed);
        }

        if (completeRun && faulted is null)
        {
            try
            {
                // The prepared session is still active while final metrics observe it.
                // Closing removes read authority; verified durable replay remains required
                // before the completed run and its captured metrics can be retained.
                await ReconcilePaperSessionAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                faulted = CombineFailures(faulted, ex);
            }
        }

        _completedCleanupTransition = stopCompleted;
        var outcome = await RecordTerminalRunStateAsync(faulted, metrics, stopCompleted, suspendRun: !completeRun).ConfigureAwait(false);
        var auditFailure = faulted ?? (outcome is { State: not OperationTerminalState.Succeeded }
            ? new InvalidOperationException(string.Join(" ", outcome.Issues.Select(static issue => issue.Message)))
            : null);
        await RecordSessionAuditAsync(auditFailure).ConfigureAwait(false);
        return outcome;
    }

    /// <summary>
    /// Finishes an operator stop admitted while host suspension was committing. The engine calls
    /// this only after ExecuteAsync chose host suspension, so report draining and strategy cleanup have
    /// finished. It closes retained run intent and saves metrics without repeating user hooks.
    /// </summary>
    internal async Task<VerifiedOperationOutcome> CompleteSuspendedRunAsync()
    {
        RequestCompletion();
        Exception? faulted = null;
        BacktestResult? metrics = null;
        try
        {
            var current = await _repository.GetRunByIdAsync(_run.RunId, CancellationToken.None).ConfigureAwait(false) ?? _run;
            if (current.LastLifecycleEvent != StrategyRunLifecycleEventType.StopRequested)
            {
                await _repository.RecordLifecycleEventAsync(
                    current.RequestStop(ActorId, "Operator completion requested as host suspension finished."),
                    StrategyRunLifecycleEventType.StopRequested,
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            try
            {
                var retained = await _repository.GetRunByIdAsync(_run.RunId, CancellationToken.None).ConfigureAwait(false);
                if (retained is not { LastLifecycleEvent: StrategyRunLifecycleEventType.StopRequested, EndedAt: null } ||
                    retained.TerminalStatus is StrategyRunStatus.Failed or StrategyRunStatus.Cancelled)
                {
                    faulted = ex;
                }
            }
            catch (Exception verificationException)
            {
                faulted = new AggregateException(ex, verificationException);
            }
        }

        var unwithdrawn = await WithdrawParkedOrdersAsync().ConfigureAwait(false);
        if (unwithdrawn > 0)
        {
            faulted = CombineFailures(faulted, new InvalidOperationException(
                $"{unwithdrawn} governed risk escalation(s) could not be withdrawn as the run ended; "
                + "an approval could still route an order this run cannot receive."));
        }

        try
        {
            metrics = BuildMetrics();
            if (faulted is null)
                await ReconcilePaperSessionAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            faulted = CombineFailures(faulted, ex);
        }

        return await RecordTerminalRunStateAsync(faulted, metrics, _completedCleanupTransition, _suspensionEvidenceFailure).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Run '{_run.RunId}' operator completion produced no retained receipt.");
    }

    private async Task ReconcilePaperSessionAsync()
    {
        if (_paperOrders is not { } paper)
            return;

        if (_orderManager.GetOpenOrders().Any(order => order.RunId == paper.Authority.RunId))
            throw new InvalidOperationException("The paper run has working orders that require reconciliation before completion.");

        var sessionId = paper.Authority.PaperSessionId;
        await paper.Sessions.CloseSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        var verification = await paper.Sessions.VerifyReplayAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        if (verification is not { IsConsistent: true, ReplaySource: "DurableFillLog" })
            throw new InvalidOperationException("The retained paper session could not be reconciled from its durable fills.");
    }

    private BacktestResult BuildMetrics()
    {
        SyncRunFinancing();
        // A run that owns a paper session is journaled by that session, financing included.
        var ledger = _paperOrders is { } paper
            ? paper.Sessions.GetLedger(paper.Authority.PaperSessionId) ?? _context.Ledger
            : _context.Ledger;
        return _metrics.Build(
            _run.Engine ?? (_run.RunType == RunType.Live ? "BrokerLive" : "BrokerPaper"),
            _context.Universe,
            _book?.Value(_context.GetLastPrice).Equity ?? _context.PortfolioValue,
            ledger,
            DateTimeOffset.UtcNow,
            // Measured only for a run that owns its paper session, read in full while the session
            // is still open; financing on a shared account has no run allocation and stays unavailable.
            runAttributedMarginInterest: _financingMeasured ? _runFinancingCharges : null,
            ledgerCoverageWarnings: _journal?.CoverageWarnings);
    }

    /// <summary>
    /// Only a completed run archives its journal outside the bounded lifecycle snapshot. Any other
    /// terminal keeps the journal out of it, so a long journal cannot stop the outcome being saved;
    /// the run's durable journal still holds the entries.
    /// </summary>
    private static BacktestResult? WithoutInlineLedger(BacktestResult? metrics)
        => metrics is null ? null : metrics with { Ledger = new Meridian.Ledger.Ledger() };

    private static Exception? CombineFailures(Exception? first, Exception? second) =>
        first is null ? second : second is null || ReferenceEquals(first, second) ? first :
            new AggregateException("Live session execution or cleanup failed.", first, second);

    /// <summary>
    /// Cancels orders still awaiting governed approval as the run ends. The run is about to
    /// be removed from the engine, so an approval granted after this point would route an
    /// order for a strategy that is no longer running — and its fills would reach no
    /// session at all. Cancelling withdraws the escalation, which is what makes the
    /// approval unreachable rather than merely unattended.
    /// </summary>
    /// <returns>How many escalations remain actionable because withdrawal failed.</returns>
    private async Task<int> WithdrawParkedOrdersAsync()
    {
        if (_parkedClientOrderIds.Count == 0)
        {
            return 0;
        }

        var unwithdrawn = 0;

        foreach (var clientOrderId in _parkedClientOrderIds.ToArray())
        {
            try
            {
                // Ask before cancelling, not after. An escalation the desk already denied
                // needs no withdrawal, and cancelling one drops its parked reservation on
                // the way to a gateway cancel that fails for an order which never routed —
                // after which the denial is no longer recognizable and an otherwise clean
                // run is recorded Failed.
                if (_orderManager.WasRiskApprovalDeclined(clientOrderId))
                {
                    _parkedClientOrderIds.Remove(clientOrderId);
                    continue;
                }

                var cancelled = await _orderManager
                    .CancelOrderAsync(clientOrderId, CancellationToken.None)
                    .ConfigureAwait(false);
                if (!cancelled.Success)
                {
                    unwithdrawn++;
                    _logger.LogError(
                        "Run {RunId} ended with order {ClientOrderId} parked, and its escalation could not be withdrawn: {Reason}",
                        _run.RunId, clientOrderId, cancelled.ErrorMessage ?? "no reason given");
                    continue;
                }

                _parkedClientOrderIds.Remove(clientOrderId);
                _logger.LogInformation(
                    "Run {RunId} ended; withdrew the governed escalation still holding order {ClientOrderId}.",
                    _run.RunId, clientOrderId);
            }
            catch (Exception ex)
            {
                unwithdrawn++;
                _logger.LogError(ex,
                    "Run {RunId} could not withdraw parked order {ClientOrderId} during teardown.",
                    _run.RunId, clientOrderId);
            }
        }

        // Ids that failed to withdraw stay tracked: they are still actionable, and clearing
        // them would lose the only record that they need resolving.
        return unwithdrawn;
    }

    private async Task<VerifiedOperationOutcome?> RecordTerminalRunStateAsync(
        Exception? faulted,
        BacktestResult? metrics,
        StrategyTransitionDto? stopCompleted,
        Exception? priorPersistenceFailure = null,
        bool suspendRun = false)
    {
        var suspending = suspendRun && faulted is null;
        _hostOnlyFinalization = suspending;
        if (!suspending && faulted is null && metrics is null)
        {
            // A verified successful completion always includes the drained run metrics.
            try
            {
                metrics = BuildMetrics();
            }
            catch (Exception ex)
            {
                faulted = ex;
            }
        }
        if (suspending && !_strategyStartAttempted)
        {
            // Cancellation before activation preserves the existing start intent. No
            // strategy execution occurred, so there is no suspension boundary to retain.
            return null;
        }

        var terminalFailure = faulted;
        StrategyRunEntry BuildTerminal(StrategyRunEntry current)
        {
            terminalFailure = faulted is null ? null : CombineFailures(faulted, priorPersistenceFailure);
            var retainedFailure = current.TerminalStatus == StrategyRunStatus.Failed;
            if (retainedFailure && !string.Equals(current.ExceptionMessage, faulted?.Message, StringComparison.Ordinal))
            {
                terminalFailure = CombineFailures(faulted, new InvalidOperationException(
                    $"Previously retained failure: {current.ExceptionType}: {current.ExceptionMessage ?? current.Reason}"));
            }

            if (terminalFailure is not null)
            {
                var failed = current.Fail(terminalFailure, "Live session execution or cleanup failed.");
                if (retainedFailure && faulted is null)
                {
                    failed = failed with
                    {
                        ExceptionType = current.ExceptionType,
                        ExceptionMessage = current.ExceptionMessage,
                        ExceptionStackTrace = current.ExceptionStackTrace
                    };
                }

                return StrategyLifecycleFactMapping.Attach(failed with
                {
                    ActorId = ActorId,
                    EndedAt = current.EndedAt ?? failed.EndedAt,
                    Metrics = WithoutInlineLedger(metrics)
                },
                    StrategyRunLifecycleEventType.Failed,
                    StrategyLifecycleInterop.EvaluateFail(_strategy.Status.ToString(), _strategy.FaultReason, terminalFailure.Message));
            }

            var completed = current.Complete(metrics) with
            {
                ActorId = ActorId,
                TerminalStatus = _completionRequested ? StrategyRunStatus.Stopped : StrategyRunStatus.Completed
            };
            var established = stopCompleted is null ? completed : StrategyLifecycleFactMapping.Attach(
                completed,
                StrategyRunLifecycleEventType.Completed,
                stopCompleted);
            return priorPersistenceFailure is null ? established : (established with
            {
                Metrics = WithoutInlineLedger(established.Metrics)
            }).EvidencePersistenceFailed(
                priorPersistenceFailure,
                "Operator completion retained metrics after a failed host-suspension evidence append.",
                ActorId);
        }

        var terminal = suspending ? _run.Suspended(ActorId) : BuildTerminal(_run);
        var eventType = terminal.LastLifecycleEvent;
        try
        {
            var latest = await _repository.GetRunByIdAsync(_run.RunId, CancellationToken.None).ConfigureAwait(false);
            if (latest is { EndedAt: not null, LastLifecycleEvent: StrategyRunLifecycleEventType.Failed })
            {
                // Another owner (the engine's undeliverable-fill path) already retained this
                // run's single Failed terminal. A second Failed append is never a valid
                // transition, and rebuilding it would move the retained end timestamp.
                return AdoptRetainedFailure(latest, faulted);
            }

            if (suspending)
            {
                // A restored paused run keeps the operator's pause across host shutdown.
                if (latest?.TerminalStatus == StrategyRunStatus.Paused)
                {
                    return null;
                }

                // A run restored paused records its activation here; it had no activation event.
                terminal = (latest ?? _run).Suspended(ActorId) with { LastActivationId = _activationId };
                eventType = StrategyRunLifecycleEventType.Suspended;
                await _repository.RecordLifecycleEventAsync(terminal, eventType, CancellationToken.None).ConfigureAwait(false);
                return null;
            }

            terminal = BuildTerminal(latest ?? _run);
            eventType = terminal.LastLifecycleEvent;
            return await PersistTerminalAsync(terminal, eventType).ConfigureAwait(false);
        }
        catch (Exception persistenceException)
        {
            _logger.LogError(persistenceException, "Run {RunId} terminal state could not be recorded.", _run.RunId);
            if (eventType == StrategyRunLifecycleEventType.Suspended &&
                await VerifyRetainedSuspensionAsync(terminal).ConfigureAwait(false))
            {
                return null;
            }

            if (eventType == StrategyRunLifecycleEventType.Suspended)
            {
                _suspensionEvidenceFailure = persistenceException;
            }

            var retainedOutcome = eventType == StrategyRunLifecycleEventType.Suspended ? null :
                await VerifyRetainedTerminalAsync(terminal, eventType).ConfigureAwait(false);
            if (retainedOutcome is not null)
            {
                return retainedOutcome;
            }

            // The append can lose a race with the engine retaining Failed for an undeliverable
            // fill. That retained failure is the run's terminal; a recovery warning appended on
            // top of it would itself be an invalid Failed -> EvidencePersistenceFailed step.
            retainedOutcome = await TryAdoptConcurrentRetainedFailureAsync(faulted ?? persistenceException)
                .ConfigureAwait(false);
            if (retainedOutcome is not null)
            {
                return retainedOutcome;
            }

            var failure = CombineFailures(terminalFailure ?? priorPersistenceFailure, persistenceException)!;
            var warning = (terminal with { Metrics = WithoutInlineLedger(terminal.Metrics) }).EvidencePersistenceFailed(
                failure,
                terminalFailure is null
                    ? "Session cleanup completed, but its shutdown evidence append failed."
                    : "Session execution or cleanup failed, and its terminal evidence append also failed.",
                ActorId);
            try
            {
                return await PersistTerminalAsync(warning, StrategyRunLifecycleEventType.EvidencePersistenceFailed)
                    .ConfigureAwait(false);
            }
            catch (Exception warningPersistenceException)
            {
                retainedOutcome = await VerifyRetainedTerminalAsync(
                    warning, StrategyRunLifecycleEventType.EvidencePersistenceFailed).ConfigureAwait(false);
                if (retainedOutcome is not null)
                {
                    return retainedOutcome;
                }

                throw new InvalidOperationException(
                    $"Run '{_run.RunId}' ended, but neither its terminal transition nor recovery warning could be retained.",
                    new AggregateException(failure, warningPersistenceException));
            }
        }
    }

    private VerifiedOperationOutcome AdoptRetainedFailure(StrategyRunEntry retained, Exception? sessionFailure)
    {
        if (sessionFailure is not null &&
            !string.Equals(retained.ExceptionMessage, sessionFailure.Message, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                sessionFailure,
                "Run {RunId} already retained a Failed terminal ({RetainedFailure}); the session's own failure is logged only.",
                _run.RunId,
                retained.ExceptionMessage ?? retained.Reason);
        }

        return StrategyRunStore.RequireTerminalOutcome(retained, StrategyRunLifecycleEventType.Failed);
    }

    private async Task<VerifiedOperationOutcome?> TryAdoptConcurrentRetainedFailureAsync(Exception sessionFailure)
    {
        try
        {
            var retained = await _repository.GetRunByIdAsync(_run.RunId, CancellationToken.None).ConfigureAwait(false);
            return retained is { EndedAt: not null, LastLifecycleEvent: StrategyRunLifecycleEventType.Failed }
                ? AdoptRetainedFailure(retained, sessionFailure)
                : null;
        }
        catch (Exception verificationException)
        {
            _logger.LogWarning(verificationException,
                "Run {RunId} retained failure could not be verified.", _run.RunId);
            return null;
        }
    }

    private async Task<bool> VerifyRetainedSuspensionAsync(StrategyRunEntry suspended)
    {
        try
        {
            var retained = await _repository.GetRunByIdAsync(_run.RunId, CancellationToken.None).ConfigureAwait(false);
            return retained is not null &&
                retained.LastLifecycleEvent == StrategyRunLifecycleEventType.Suspended &&
                retained.LifecycleEventAtUtc == suspended.LifecycleEventAtUtc &&
                retained.EndedAt is null && retained.TerminalStatus == suspended.TerminalStatus;
        }
        catch (Exception verificationException)
        {
            _logger.LogWarning(verificationException,
                "Run {RunId} suspension persistence could not be verified.", _run.RunId);
            return false;
        }
    }

    private async Task<VerifiedOperationOutcome?> VerifyRetainedTerminalAsync(
        StrategyRunEntry terminal,
        StrategyRunLifecycleEventType eventType)
    {
        try
        {
            // A repository can commit and then fail while returning its receipt. Verify this
            // exact transition before appending a warning or reporting an unretained outcome.
            var retained = await _repository.GetRunByIdAsync(_run.RunId, CancellationToken.None).ConfigureAwait(false);
            if (retained is not null && retained.LastLifecycleEvent == eventType &&
                retained.LifecycleEventAtUtc == terminal.LifecycleEventAtUtc &&
                retained.EndedAt == terminal.EndedAt &&
                retained.ExceptionMessage == terminal.ExceptionMessage)
            {
                return StrategyRunStore.RequireTerminalOutcome(retained, eventType);
            }
        }
        catch (Exception verificationException)
        {
            _logger.LogWarning(verificationException,
                "Run {RunId} terminal persistence could not be verified.", _run.RunId);
        }

        return null;
    }

    private async Task<VerifiedOperationOutcome> PersistTerminalAsync(
        StrategyRunEntry entry,
        StrategyRunLifecycleEventType eventType)
    {
        var outcome = await _repository.RecordLifecycleEventWithOutcomeAsync(entry, eventType, CancellationToken.None)
            .ConfigureAwait(false);
        return VerifiedOperationOutcomeValidator.ValidateAndThrow(outcome
            ?? throw new InvalidOperationException($"Lifecycle event '{eventType}' did not produce a terminal operation receipt."));
    }

    private async Task RecordSessionAuditAsync(Exception? faulted)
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
                Action: faulted is null ? "LiveRunSessionEnded" : "LiveRunSessionFailed",
                Outcome: faulted is null ? "Completed" : "Failed",
                OccurredAt: DateTimeOffset.UtcNow,
                Actor: ActorId,
                RunId: _run.RunId,
                CorrelationId: _run.RunId,
                Message: faulted?.Message ?? $"Processed {_metrics.EventsProcessed} events.",
                Scope: $"run:{_run.RunId}/strategy:{_run.StrategyId}"), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Run {RunId} session audit could not be recorded.", _run.RunId);
        }
    }
}
