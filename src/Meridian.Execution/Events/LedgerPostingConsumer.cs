using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Execution.Serialization;
using Meridian.Storage.Ledger;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Execution.Events;

/// <summary>
/// Background consumer that listens to <see cref="TradeExecutedEvent"/> instances and
/// posts corresponding double-entry journal entries to an attached <see cref="Ledger"/>.
/// </summary>
/// <remarks>
/// This class implements the event-driven decoupling pattern described in the architectural
/// enhancement plan. The portfolio layer publishes events; this consumer writes to the ledger
/// asynchronously, removing the synchronous ledger dependency from hot execution paths.
///
/// The channel is bounded (capacity configurable via constructor) and applies backpressure
/// when full so trade-fill events are never silently discarded.
/// </remarks>
public sealed class LedgerPostingConsumer : IScopedTradeEventPublisher, IRetainedTradeEventPublisher, IAsyncDisposable
{
    private static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultCancellationTimeout = TimeSpan.FromSeconds(1);

    /// <summary>First in-process retry delay for a fill whose posting failed.</summary>
    public static readonly TimeSpan DefaultFailedPostingRetryInterval = TimeSpan.FromMinutes(1);

    // A posting that keeps failing (closed period, unmastered security) needs an operator, so
    // the delay doubles up to this cap instead of retrying — and logging — every interval.
    private static readonly TimeSpan MaximumFailedPostingRetryInterval = TimeSpan.FromMinutes(15);

    private const string TradeFillActivityType = "trade-fill";

    // Opt-in trade-identity tags the statement-reconciliation projection
    // (LedgerJournalInternalTransactionSource) reads to exact-match a posted trade journal
    // against a custodian statement row through the matcher's FITID rule.
    private const string ReconciliationQuantityTag = "quantity";
    private const string ReconciliationExternalTransactionIdTag = "externalTransactionId";

    private readonly ITradeFillLedgerPostingTarget _postingTarget;
    private readonly bool _requireCurrentAccountingEvidence;
    private readonly IChartOfAccounts _chartOfAccounts = StandardChartOfAccounts.Instance;
    private readonly IAutomatedTradeFillAccountingService? _automatedAccounting;
    private readonly Ledger.Ledger? _projectionLedger;
    private readonly Channel<PendingTradeFillPosting> _channel;
    private readonly ITradeFillPostingStore _postingStore;
    private readonly TradeFillLedgerPostingContext _postingContext;
    private readonly ITradeFillLotEvidenceSource? _lotEvidence;
    private readonly Func<CancellationToken, Task<string?>>? _ownerTenant;
    private readonly string _postingScope;
    private readonly TradeFillPostingScopeIdentity _scopeIdentity;
    private readonly TaskCompletionSource _recoveryLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _initialReplayCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _processingTask;
    private readonly CancellationTokenSource _cts = new();
    private readonly ILogger<LedgerPostingConsumer> _logger;
    private readonly ISecurityValidationGateService? _securityValidationGate;
    private readonly bool _requireSecurityMasterPostingGate;
    private readonly TimeSpan _drainTimeout;
    private readonly TimeSpan _cancellationTimeout;
    private readonly TimeSpan _failedPostingRetryInterval;

    // Fills whose posting failed in this process. Only these are re-read from the store on a
    // retry pass, so a fill still queued in the channel is never processed twice in a row.
    private readonly ConcurrentDictionary<Guid, byte> _failedFillIds = new();
    private TimeSpan _currentRetryDelay;
    private long _nextRetryAtTimestamp;
    private readonly object _disposeSync = new();
    private readonly object _postingBoundarySync = new();
    private Task? _disposeTask;
    private bool _postingDisabled;
    private int _disposeStarted;
    private int _cancellationSourceDisposed;

    // Set when the posting loop stops for any reason other than shutdown. Nothing drains the
    // channel after that, so acceptance must fail closed instead of waiting on capacity that
    // will never free — a blocked publisher is silent: the ledger simply stops receiving
    // postings while trading continues.
    private Exception? _processingFailure;

    internal Task ProcessingCompletion => _processingTask;

    /// <summary>
    /// Why the posting loop stopped outside shutdown, or null while it is running. A stopped
    /// loop accepts no further fills until the host restarts.
    /// </summary>
    public string? ProcessingFailure => Volatile.Read(ref _processingFailure)?.Message;

    /// <inheritdoc />
    public string PostingScope => _postingScope;

    /// <inheritdoc />
    public TradeFillPostingScopeIdentity ScopeIdentity => _scopeIdentity;

    /// <summary>
    /// Initialises a new <see cref="LedgerPostingConsumer"/> bound to one durable accounting scope.
    /// </summary>
    /// <param name="postingTarget">Caller-owned durable posting target for the authoritative journal store.</param>
    /// <param name="logger">Logger for diagnostic output.</param>
    /// <param name="postingStore">Durable accepted-fill handoff owned by the same accounting scope.</param>
    /// <param name="postingContext">Exact ledger aggregate, book, and period scope represented by the store.</param>
    /// <param name="projectionLedger">Optional rebuildable in-memory projection updated after durable persistence.</param>
    /// <param name="channelCapacity">
    ///     Maximum number of un-processed events to buffer before additional publishes block
    ///     until the consumer drains capacity (backpressure).
    ///     Defaults to 10 000.
    /// </param>
    /// <param name="drainTimeout">
    ///     Maximum time to drain queued fills during disposal before cancellation begins.
    ///     Defaults to five seconds.
    /// </param>
    /// <param name="cancellationTimeout">
    ///     Maximum time allowed for each cancellation shutdown phase before disposal returns and
    ///     observes the non-cooperative worker through deferred cleanup. Defaults to one second.
    /// </param>
    public LedgerPostingConsumer(
        ITradeFillLedgerPostingTarget postingTarget,
        ILogger<LedgerPostingConsumer> logger,
        ITradeFillPostingStore postingStore,
        TradeFillLedgerPostingContext postingContext,
        Ledger.Ledger? projectionLedger = null,
        int channelCapacity = 10_000,
        ISecurityValidationGateService? securityValidationGate = null,
        bool requireSecurityMasterPostingGate = true,
        TimeSpan? drainTimeout = null,
        TimeSpan? cancellationTimeout = null)
        : this(postingTarget, logger, postingStore, postingContext, false, null, projectionLedger,
            channelCapacity, securityValidationGate, requireSecurityMasterPostingGate,
            drainTimeout, cancellationTimeout)
    {
    }

    /// <summary>Preserves current evidence admission for native paper fills and retained replay.</summary>
    public LedgerPostingConsumer(
        ITradeFillLedgerPostingTarget postingTarget,
        ILogger<LedgerPostingConsumer> logger,
        ITradeFillPostingStore postingStore,
        TradeFillLedgerPostingContext postingContext,
        bool requireCurrentAccountingEvidence,
        Ledger.Ledger? projectionLedger = null,
        int channelCapacity = 10_000,
        ISecurityValidationGateService? securityValidationGate = null,
        bool requireSecurityMasterPostingGate = true,
        TimeSpan? drainTimeout = null,
        TimeSpan? cancellationTimeout = null)
        : this(postingTarget, logger, postingStore, postingContext, requireCurrentAccountingEvidence, null,
            projectionLedger, channelCapacity, securityValidationGate, requireSecurityMasterPostingGate,
            drainTimeout, cancellationTimeout)
    {
    }

    /// <summary>Adds the opt-in adapter without adding an ambiguous native constructor overload.</summary>
    public static LedgerPostingConsumer CreateWithAccountingAdapter(
        ITradeFillLedgerPostingTarget postingTarget,
        ILogger<LedgerPostingConsumer> logger,
        ITradeFillPostingStore postingStore,
        TradeFillLedgerPostingContext postingContext,
        IAutomatedTradeFillAccountingService? automatedAccounting,
        bool requireCurrentAccountingEvidence = false,
        Ledger.Ledger? projectionLedger = null,
        int channelCapacity = 10_000,
        ISecurityValidationGateService? securityValidationGate = null,
        bool requireSecurityMasterPostingGate = true,
        TimeSpan? drainTimeout = null,
        TimeSpan? cancellationTimeout = null,
        TimeSpan? failedPostingRetryInterval = null,
        ITradeFillLotEvidenceSource? lotEvidence = null,
        Func<CancellationToken, Task<string?>>? ownerTenant = null)
        => new(postingTarget, logger, postingStore, postingContext, requireCurrentAccountingEvidence,
            automatedAccounting, projectionLedger, channelCapacity, securityValidationGate,
            requireSecurityMasterPostingGate, drainTimeout, cancellationTimeout, failedPostingRetryInterval, lotEvidence, ownerTenant);

    private LedgerPostingConsumer(
        ITradeFillLedgerPostingTarget postingTarget,
        ILogger<LedgerPostingConsumer> logger,
        ITradeFillPostingStore postingStore,
        TradeFillLedgerPostingContext postingContext,
        bool requireCurrentAccountingEvidence,
        IAutomatedTradeFillAccountingService? automatedAccounting,
        Ledger.Ledger? projectionLedger = null,
        int channelCapacity = 10_000,
        ISecurityValidationGateService? securityValidationGate = null,
        bool requireSecurityMasterPostingGate = true,
        TimeSpan? drainTimeout = null,
        TimeSpan? cancellationTimeout = null,
        TimeSpan? failedPostingRetryInterval = null,
        ITradeFillLotEvidenceSource? lotEvidence = null,
        Func<CancellationToken, Task<string?>>? ownerTenant = null)
    {
        ArgumentNullException.ThrowIfNull(postingTarget);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(postingStore);
        ArgumentNullException.ThrowIfNull(postingContext);
        if (channelCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(channelCapacity));
        postingContext = postingContext.Validate();
        var expectedScopeIdentity = TradeFillPostingScopeIdentity.FromContext(postingContext);
        var postingStoreScopeIdentity = postingStore.ScopeIdentity.Validate();
        if (!string.Equals(
                postingStoreScopeIdentity.PostingScope,
                postingStore.PostingScope,
                StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Posting store scope identity label does not match its configured posting scope.",
                nameof(postingStore));
        }
        if (!string.Equals(postingStore.PostingScope, postingContext.PostingScope, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Posting store scope '{postingStore.PostingScope}' does not match ledger scope '{postingContext.PostingScope}'.",
                nameof(postingContext));
        }
        if (postingStoreScopeIdentity.IsExact && postingStoreScopeIdentity != expectedScopeIdentity)
        {
            throw new ArgumentException(
                $"Posting store scope identity '{postingStoreScopeIdentity}' does not match ledger scope identity '{expectedScopeIdentity}'.",
                nameof(postingContext));
        }

        if (postingContext.AccountingProtocolVersion == 2 && automatedAccounting is null)
            throw new InvalidOperationException("Canonical fill accounting requires its authorized automatic accounting service.");
        if (postingContext.AccountingProtocolVersion == 1 && automatedAccounting is not null)
            throw new InvalidOperationException("An automatic accounting service cannot reinterpret a legacy posting scope.");
        _automatedAccounting = automatedAccounting;
        _lotEvidence = lotEvidence;
        _ownerTenant = ownerTenant;
        _postingTarget = postingTarget;
        _requireCurrentAccountingEvidence = requireCurrentAccountingEvidence;
        _projectionLedger = projectionLedger;
        _logger = logger;
        _postingStore = postingStore;
        _postingContext = postingContext;
        _postingScope = postingContext.PostingScope;
        _scopeIdentity = postingStoreScopeIdentity.IsExact
            ? expectedScopeIdentity
            : postingStoreScopeIdentity;
        _securityValidationGate = securityValidationGate;
        _requireSecurityMasterPostingGate = requireSecurityMasterPostingGate;
        _drainTimeout = RequirePositiveTimeout(drainTimeout, DefaultDrainTimeout, nameof(drainTimeout));
        _cancellationTimeout = RequirePositiveTimeout(
            cancellationTimeout,
            DefaultCancellationTimeout,
            nameof(cancellationTimeout));
        _failedPostingRetryInterval = failedPostingRetryInterval ?? DefaultFailedPostingRetryInterval;
        if (_failedPostingRetryInterval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(failedPostingRetryInterval));
        _currentRetryDelay = _failedPostingRetryInterval;

        var options = new BoundedChannelOptions(channelCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = false,
            SingleReader = true
        };
        _channel = Channel.CreateBounded<PendingTradeFillPosting>(options);
        _processingTask = Task.Run(() => ProcessAsync(_cts.Token));
    }

    /// <summary>
    /// Durably accepts a <see cref="TradeExecutedEvent"/> for asynchronous ledger posting.
    /// Returning means the fill can replay after restart. While the channel has capacity the
    /// call returns after the WAL append; when full it blocks until the consumer frees space.
    /// </summary>
    /// <exception cref="ChannelClosedException">
    ///     Disposal prevented acceptance, or the fill was durably accepted but the live channel
    ///     closed before enqueue; in the latter case the exception message confirms restart replay.
    /// </exception>
    public void Publish(TradeExecutedEvent tradeEvent)
        // Sync bridge for legacy publishers; the fill-processing path awaits PublishAsync so
        // storage backpressure never blocks a thread there.
        => PublishAsync(tradeEvent).GetAwaiter().GetResult();

    /// <summary>
    /// Durably accepts a <see cref="TradeExecutedEvent"/> for asynchronous ledger posting.
    /// Returning means the fill can replay after restart. While the channel has capacity the
    /// call returns after the WAL append; when full it awaits until the consumer frees space.
    /// Intentionally not cancellable: once called, the fill must reach the durable store.
    /// </summary>
    /// <exception cref="ChannelClosedException">
    ///     Disposal prevented acceptance, or the fill was durably accepted but the live channel
    ///     closed before enqueue; in the latter case the exception message confirms restart replay.
    /// </exception>
    public Task PublishAsync(TradeExecutedEvent tradeEvent) => PublishCoreAsync(tradeEvent, retainedRecovery: false);

    Task IRetainedTradeEventPublisher.PublishRecoveredAsync(
        TradeExecutedEvent tradeEvent,
        TradeFillPostingScopeIdentity retainedScopeIdentity)
    {
        var retained = retainedScopeIdentity.Validate();
        if (!retained.IsExact || !ScopeIdentity.IsExact || retained != ScopeIdentity)
            throw new InvalidDataException("Retained trade-fill recovery must match the consumer's exact accounting scope.");
        return PublishCoreAsync(tradeEvent, retainedRecovery: true);
    }

    private async Task PublishCoreAsync(TradeExecutedEvent tradeEvent, bool retainedRecovery)
    {
        ArgumentNullException.ThrowIfNull(tradeEvent);
        if (_requireCurrentAccountingEvidence && !retainedRecovery && tradeEvent.AccountingEvidenceVersion != 1)
            throw new InvalidDataException("New trade fills require accounting evidence version 1; legacy events are supported only by retained recovery or explicit compatibility consumers.");
        if (Volatile.Read(ref _disposeStarted) != 0)
        {
            throw new ChannelClosedException(
                $"LedgerPostingConsumer is disposed; fill {tradeEvent.FillId} for {tradeEvent.Symbol} was not accepted.");
        }

        // Establish a strict cut between restart replay and live acceptance so a fill cannot
        // appear in both the recovered snapshot and the channel during consumer startup.
        await _recoveryLoaded.Task.ConfigureAwait(false);
        if (Volatile.Read(ref _disposeStarted) != 0)
        {
            throw new ChannelClosedException(
                $"LedgerPostingConsumer is disposed; fill {tradeEvent.FillId} for {tradeEvent.Symbol} was not accepted.");
        }

        // A stopped posting loop means nothing will drain what is accepted here, so refuse
        // before taking the fill rather than stranding it behind a reader that is gone.
        ThrowIfProcessingFailed(tradeEvent);

        // The publisher contract intentionally applies storage backpressure here: returning
        // means the executed fill is durably replayable even if this process stops.
        var acceptance = await _postingStore
            .AcceptAsync(tradeEvent, CancellationToken.None)
            .ConfigureAwait(false);
        if (!acceptance.ShouldEnqueue)
        {
            if (acceptance.WasAlreadyPosted && _postingContext.AccountingProtocolVersion == 2
                && await _automatedAccounting!.TryRecoverCompletedAsync(tradeEvent, _postingContext, CancellationToken.None).ConfigureAwait(false) is null)
                throw new InvalidDataException("The remembered posted fill has no complete, matching authoritative accounting receipts.");
            return;
        }

        var posting = acceptance.Posting
            ?? throw new InvalidOperationException("A newly accepted trade fill is missing its durable posting envelope.");

        // Fast path: capacity available.
        if (_channel.Writer.TryWrite(posting))
            return;

        // Slow path: channel full. Hold the publisher until the consumer drains capacity
        // rather than dropping the fill — a dropped fill silently corrupts the books.
        _logger.LogWarning(
            "LedgerPostingConsumer channel is full; applying backpressure for fill {FillId} on {Symbol}",
            tradeEvent.FillId, tradeEvent.Symbol);

        while (!_channel.Writer.TryWrite(posting))
        {
            // Re-checked every iteration: the reader can stop while this publisher is already
            // waiting, and capacity would then never free. The fill is durable either way, so
            // surfacing the stall beats blocking here indefinitely.
            ThrowIfProcessingFailed(tradeEvent);

            var channelOpen = await _channel.Writer.WaitToWriteAsync().ConfigureAwait(false);
            if (!channelOpen)
            {
                throw new ChannelClosedException(
                    $"LedgerPostingConsumer is disposed; durable fill {tradeEvent.FillId} for {tradeEvent.Symbol} will replay on restart.");
            }
        }
    }

    /// <summary>Completes retained accounting effects before the host hydrates its paper projection.</summary>
    internal async Task RecoverBeforeHostStartupAsync(IReadOnlyList<TradeExecutedEvent> fallback, CancellationToken ct)
    {
        await _initialReplayCompleted.Task.WaitAsync(ct).ConfigureAwait(false);
        foreach (var fill in fallback)
        {
            var acceptance = await _postingStore.AcceptAsync(fill, ct).ConfigureAwait(false);
            if (acceptance.WasAlreadyPosted)
            {
                if (await _automatedAccounting!.TryRecoverCompletedAsync(fill, _postingContext, ct).ConfigureAwait(false) is null)
                    throw new InvalidDataException("A retained startup fill has no complete authoritative receipts.");
            }
            else if (acceptance.Posting is { } posting)
                await ProcessPostingAsync(posting, ct).ConfigureAwait(false);
        }
        if ((await _postingStore.LoadPendingAsync(ct).ConfigureAwait(false)).Count != 0)
            throw new InvalidOperationException("Canonical paper startup is blocked by unresolved retained fill accounting; review its posting failure evidence.");
    }

    /// <summary>
    /// Stops accepting fills, gives accepted fills one bounded drain window, and then applies a
    /// bounded cancellation fallback. Repeated calls await the same shutdown operation. Once the
    /// method returns, no in-flight validation can cross the posting boundary into the ledger.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (_disposeSync)
        {
            Interlocked.Exchange(ref _disposeStarted, 1);
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        // Complete the writer first: blocked and future publishers now fail deterministically,
        // while the reader gets one bounded opportunity to drain fills already accepted.
        _channel.Writer.TryComplete();

        if (await WaitForProcessingAsync(_drainTimeout).ConfigureAwait(false))
        {
            ClosePostingBoundary();
            DisposeCancellationSource();
            return;
        }

        // Prevent a non-cooperative in-flight dependency from returning after disposal and
        // mutating the ledger. The guarded posting section is synchronous and contains no I/O.
        ClosePostingBoundary();
        var pendingEventCount = _channel.Reader.CanCount ? _channel.Reader.Count : -1;
        _logger.LogWarning(
            "LedgerPostingConsumer did not drain within {DrainTimeout}; cancelling the worker with {PendingEventCount} accepted fills still queued",
            _drainTimeout,
            pendingEventCount);

        var cancellationTask = _cts.CancelAsync();
        if (!await WaitForTaskAsync(cancellationTask, _cancellationTimeout).ConfigureAwait(false))
        {
            _logger.LogError(
                "LedgerPostingConsumer cancellation callbacks did not finish within {CancellationTimeout}; deferred cleanup will observe completion",
                _cancellationTimeout);
            ObserveDeferredShutdown(cancellationTask);
            return;
        }

        if (!await WaitForProcessingAsync(_cancellationTimeout).ConfigureAwait(false))
        {
            _logger.LogError(
                "LedgerPostingConsumer worker did not stop within {CancellationTimeout} after cancellation; deferred cleanup will observe completion",
                _cancellationTimeout);
            ObserveDeferredShutdown(Task.CompletedTask);
            return;
        }

        DisposeCancellationSource();
    }

    private async Task<bool> WaitForProcessingAsync(TimeSpan timeout)
    {
        try
        {
            await _processingTask.WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            return true;
        }
    }

    private static async Task<bool> WaitForTaskAsync(Task task, TimeSpan timeout)
    {
        try
        {
            await task.WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private void ClosePostingBoundary()
    {
        lock (_postingBoundarySync)
        {
            _postingDisabled = true;
        }
    }

    private void ObserveDeferredShutdown(Task cancellationTask)
        => _ = ObserveDeferredShutdownAsync(cancellationTask);

    private async Task ObserveDeferredShutdownAsync(Task cancellationTask)
    {
        try
        {
            await cancellationTask.ConfigureAwait(false);
            await _processingTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Expected after the bounded drain window expires.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LedgerPostingConsumer deferred shutdown failed");
        }
        finally
        {
            DisposeCancellationSource();
        }
    }

    private void DisposeCancellationSource()
    {
        if (Interlocked.Exchange(ref _cancellationSourceDisposed, 1) == 0)
        {
            _cts.Dispose();
        }
    }

    private static TimeSpan RequirePositiveTimeout(
        TimeSpan? configured,
        TimeSpan fallback,
        string parameterName)
    {
        var timeout = configured ?? fallback;
        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(parameterName, "Shutdown timeout must be positive and finite.");
        }

        return timeout;
    }

    // -------------------------------------------------------------------------
    // Private helpers
    // -------------------------------------------------------------------------

    private async Task ProcessAsync(CancellationToken ct)
    {
        try
        {
            var recovered = await _postingStore.LoadPendingAsync(ct).ConfigureAwait(false);
            _recoveryLoaded.TrySetResult();
            foreach (var posting in recovered)
            {
                ct.ThrowIfCancellationRequested();
                await ProcessPostingAsync(posting, ct).ConfigureAwait(false);
            }

            _initialReplayCompleted.TrySetResult();

            // One outstanding wait at a time: the channel is single-reader, so the same wait is
            // carried across retry passes rather than issued again.
            Task<bool>? channelWait = null;
            while (true)
            {
                while (_channel.Reader.TryRead(out var posting))
                    await ProcessPostingAsync(posting, ct).ConfigureAwait(false);

                channelWait ??= _channel.Reader.WaitToReadAsync(ct).AsTask();
                if (!channelWait.IsCompleted && RetryIsScheduled)
                {
                    var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), Volatile.Read(ref _nextRetryAtTimestamp));
                    if (remaining > TimeSpan.Zero)
                    {
                        using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var delay = Task.Delay(remaining, delayCancellation.Token);
                        if (await Task.WhenAny(channelWait, delay).ConfigureAwait(false) != delay)
                        {
                            await delayCancellation.CancelAsync().ConfigureAwait(false);
                            continue;
                        }

                        await delay.ConfigureAwait(false);
                    }

                    await RetryFailedPostingsAsync(ct).ConfigureAwait(false);
                    continue;
                }

                if (!await channelWait.ConfigureAwait(false))
                    break;
                channelWait = null;
            }
        }
        catch (Exception ex)
        {
            // Publish the fault before completing the recovery gate: a publisher released by
            // that gate must observe the failure rather than proceed into a channel that no
            // longer has a reader.
            if (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                Volatile.Write(ref _processingFailure, ex);

                // Completing the writer wakes publishers already parked in WaitToWriteAsync;
                // setting the field alone would leave them waiting on capacity that no reader
                // will ever free.
                _channel.Writer.TryComplete(ex);

                _logger.LogCritical(
                    ex,
                    "Ledger posting consumer stopped for scope {PostingScope}; accepted fills remain durable and " +
                    "replay on restart, but no further fills can be accepted until it is restarted",
                    _postingScope);
            }

            _recoveryLoaded.TrySetException(ex);
            _initialReplayCompleted.TrySetException(ex);
            throw;
        }
    }

    /// <summary>
    /// Throws when the posting loop has stopped outside shutdown. Acceptance must fail closed
    /// there: the channel has no reader, so waiting on capacity would block the caller forever
    /// and hide the fact that the ledger is no longer being posted to.
    /// </summary>
    private void ThrowIfProcessingFailed(TradeExecutedEvent tradeEvent)
    {
        var failure = Volatile.Read(ref _processingFailure);
        if (failure is null)
            return;

        throw new ChannelClosedException(
            $"LedgerPostingConsumer for scope '{_postingScope}' stopped processing; fill {tradeEvent.FillId} " +
            $"for {tradeEvent.Symbol} was not accepted.",
            failure);
    }

    private bool RetryIsScheduled => _failedPostingRetryInterval > TimeSpan.Zero && !_failedFillIds.IsEmpty;

    /// <summary>
    /// Re-attempts fills whose posting failed in this process. Without this a transient ledger
    /// outage left accepted fills unbooked until the next host restart. Replay is the same
    /// idempotent path startup recovery uses: deterministic journals already in the ledger are
    /// detected rather than posted again.
    /// </summary>
    private async Task RetryFailedPostingsAsync(CancellationToken ct)
    {
        IReadOnlyList<PendingTradeFillPosting> pending;
        try
        {
            pending = await _postingStore.LoadPendingAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Could not load pending fills for scope {PostingScope} to retry failed postings; retrying later",
                _postingScope);
            ScheduleNextRetry(backOff: true);
            return;
        }

        var stillPending = new HashSet<Guid>();
        var attempted = 0;
        foreach (var posting in pending.OrderBy(static posting => posting.StoreSequence))
        {
            var fillId = posting.TradeEvent.FillId;
            if (!_failedFillIds.ContainsKey(fillId))
                continue;

            stillPending.Add(fillId);
            ct.ThrowIfCancellationRequested();
            attempted++;
            await ProcessPostingAsync(posting, ct).ConfigureAwait(false);
        }

        // A fill acknowledged by another path (startup recovery) is no longer pending.
        foreach (var fillId in _failedFillIds.Keys)
        {
            if (!stillPending.Contains(fillId))
                _failedFillIds.TryRemove(fillId, out _);
        }

        var remaining = _failedFillIds.Count;
        _logger.LogInformation(
            "Retried {AttemptedCount} failed fill posting(s) for scope {PostingScope}; {RemainingCount} still pending",
            attempted,
            _postingScope,
            remaining);
        ScheduleNextRetry(backOff: remaining > 0);
    }

    private void ScheduleNextRetry(bool backOff)
    {
        if (_failedPostingRetryInterval <= TimeSpan.Zero)
            return;

        _currentRetryDelay = backOff
            ? TimeSpan.FromTicks(Math.Min(_currentRetryDelay.Ticks * 2, Math.Max(MaximumFailedPostingRetryInterval.Ticks, _failedPostingRetryInterval.Ticks)))
            : _failedPostingRetryInterval;
        Volatile.Write(
            ref _nextRetryAtTimestamp,
            Stopwatch.GetTimestamp() + (long)(_currentRetryDelay.TotalSeconds * Stopwatch.Frequency));
    }

    private void TrackFailedPosting(Guid fillId)
    {
        if (_failedPostingRetryInterval <= TimeSpan.Zero)
            return;

        var hadFailures = !_failedFillIds.IsEmpty;
        if (_failedFillIds.TryAdd(fillId, 0) && !hadFailures)
        {
            // First failure since the backlog was last clear: start from the base interval.
            _currentRetryDelay = _failedPostingRetryInterval;
            Volatile.Write(
                ref _nextRetryAtTimestamp,
                Stopwatch.GetTimestamp() + (long)(_currentRetryDelay.TotalSeconds * Stopwatch.Frequency));
        }
    }

    private async Task ProcessPostingAsync(PendingTradeFillPosting posting, CancellationToken ct)
    {
        var evt = posting.TradeEvent;
        try
        {
            var result = await PostEventAsync(evt, ct).ConfigureAwait(false);
            if (!result.Posted)
            {
                TrackFailedPosting(evt.FillId);
                await RecordFailureSafelyAsync(evt, result.Failure!, null).ConfigureAwait(false);
                return;
            }

            // Acknowledgement is intentionally not cancellable after ledger mutation. If it
            // fails, the pending record survives and replay detects the existing fill journals.
            if (evt.Origin is not null && _postingStore is WalTradeFillPostingStore)
                await _postingStore.MarkPostedWithEvidenceAsync(evt.FillId, result.Components, CancellationToken.None).ConfigureAwait(false);
            else
                await _postingStore.MarkPostedAsync(evt.FillId, CancellationToken.None).ConfigureAwait(false);
            _failedFillIds.TryRemove(evt.FillId, out _);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            TrackFailedPosting(evt.FillId);
            await RecordFailureSafelyAsync(evt, ex.Message, ex).ConfigureAwait(false);
        }
    }

    private async Task RecordFailureSafelyAsync(
        TradeExecutedEvent evt,
        string failure,
        Exception? exception)
    {
        try
        {
            await _postingStore.RecordFailureAsync(evt.FillId, failure, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception persistenceException)
        {
            _logger.LogError(
                persistenceException,
                "Failed to append reconciliation handoff for fill {FillId} ({Symbol}); the original pending WAL record remains unacknowledged",
                evt.FillId,
                evt.Symbol);
        }

        _logger.LogError(
            exception,
            "Failed to post ledger entries for fill {FillId} ({Symbol}); the fill remains pending for replay",
            evt.FillId,
            evt.Symbol);
    }

    private async Task<LedgerPostingAttempt> PostEventAsync(TradeExecutedEvent evt, CancellationToken ct)
    {
        lock (_postingBoundarySync)
        {
            if (_postingDisabled || ct.IsCancellationRequested)
                throw new OperationCanceledException("Ledger posting consumer is shutting down.", ct);
        }

        if (_postingContext.AccountingProtocolVersion == 2
            && await _automatedAccounting!.TryRecoverCompletedAsync(evt, _postingContext, ct).ConfigureAwait(false) is { } recovered)
        {
            foreach (var entry in recovered)
                UpdateProjection(entry, evt.FillId);
            return LedgerPostingAttempt.Success(recovered);
        }

        // A broker fill arrives without lot evidence because the live portfolio is read-only. The
        // composed lot book supplies it here, in acceptance order, so a held fill is retried.
        var lotEvidence = _postingContext.AccountingProtocolVersion == 1
            && evt is { AccountingEvidenceVersion: 1, AccountingEvidence: null } ? _lotEvidence : null;
        LedgerPostingSecurityGateResult securityGate;
        string? tenant = null;
        try
        {
            // Canonical accounting enters the tenant of its own posting grant.
            if (_ownerTenant is not null && _postingContext.AccountingProtocolVersion == 1)
                tenant = await _ownerTenant(ct).ConfigureAwait(false);
            securityGate = await EvaluateSecurityMasterPostingGateAsync(evt, ct).ConfigureAwait(false);
        }
        catch (Exception) when (lotEvidence is not null && !ct.IsCancellationRequested)
        {
            await lotEvidence.HoldAsync(evt, ct).ConfigureAwait(false);
            throw;
        }

        // Posting runs outside any request, so the stores refuse it unless it names its tenant.
        using var authority = tenant is null ? null : FundScopeTenantAuthority.Enter(tenant, "trade-fill-posting");

        if (!securityGate.CanPost)
        {
            if (lotEvidence is not null)
                await lotEvidence.HoldAsync(evt, ct).ConfigureAwait(false);
            _logger.LogError(
                "Blocked ledger posting for fill {FillId} on {Symbol}: {Reason}",
                evt.FillId,
                evt.Symbol,
                securityGate.Reason);
            return LedgerPostingAttempt.Failed(securityGate.Reason);
        }

        if (_postingContext.AccountingProtocolVersion == 2)
        {
            var committed = await _automatedAccounting!.PostAsync(evt, _postingContext,
                securityGate.SecurityId ?? throw new InvalidDataException("A canonical fill requires a Security Master identity."), ct)
                .ConfigureAwait(false);
            foreach (var entry in committed)
                UpdateProjection(entry, evt.FillId);
            return LedgerPostingAttempt.Success(committed);
        }

        if (lotEvidence is not null)
        {
            evt = await lotEvidence.ResolveAsync(evt, securityGate.SecurityId
                ?? throw new InvalidDataException($"Fill '{evt.FillId:D}' has no resolved Security Master identity."), ct)
                .ConfigureAwait(false);
        }

        var expectedJournals = BuildCanonicalJournals(evt, securityGate);
        var confirmedJournals = new List<JournalEntry>();
        foreach (var expectedJournal in expectedJournals)
        {
            lock (_postingBoundarySync)
            {
                if (_postingDisabled || ct.IsCancellationRequested)
                    throw new OperationCanceledException("Ledger posting consumer is shutting down.", ct);
            }

            var write = AccountingPostingCommandValidator.NormalizeAndValidate(BuildDurableWrite(evt, expectedJournal));
            // A buy-to-cover fill posted before cover accounting retained a two-line journal under
            // this same journal id. Offer that exact earlier shape so a fill interrupted across
            // the upgrade can finish replay; it is only ever matched against a journal that is
            // already retained, never appended.
            var earlierShape = BuildPreCoverAccountingTradeJournal(evt, securityGate, expectedJournal) is { } earlierJournal
                ? AccountingPostingCommandValidator.NormalizeAndValidate(BuildDurableWrite(evt, earlierJournal))
                : null;
            var confirmation = await _postingTarget
                .PostAndConfirmAsync(write, earlierShape, ct)
                .ConfigureAwait(false);
            if (!confirmation.WasAppended
                && earlierShape is not null
                && confirmation.RetainedRecord.Entry.Lines.Count == earlierShape.Entry.Lines.Count
                && confirmation.RetainedRecord.Entry.Lines.Count != write.Entry.Lines.Count)
            {
                // Everything below still compares the retained record exactly, now against the
                // earlier shape. The retained journal is not rewritten: it keeps the pre-change
                // booking, which this replay does not correct.
                _logger.LogWarning(
                    "Fill {FillId} on {Symbol} replays against a buy-to-cover journal retained before cover accounting; the retained journal is kept as posted.",
                    evt.FillId,
                    evt.Symbol);
                write = earlierShape;
            }

            var comparisonJournal = confirmation.WasAppended ? write.Entry
                : TradeFillCashFlowReplayCompatibility.SelectCandidate(write.Entry, confirmation.RetainedRecord.Entry);
            DurableLedgerPostingTarget.VerifyRetainedEntry(confirmation.RetainedRecord, write with { Entry = comparisonJournal });
            EnsureCanonicalJournalMatches(
                comparisonJournal,
                confirmation.RetainedRecord.Entry,
                evt.FillId,
                expectedJournal.Metadata.ActivityType ?? "unknown");

            // The authoritative append/read-back is complete. The in-memory ledger is only a
            // rebuildable projection and is deliberately updated afterward.
            lock (_postingBoundarySync)
            {
                if (_postingDisabled || ct.IsCancellationRequested)
                    throw new OperationCanceledException("Ledger posting consumer is shutting down.", ct);
                UpdateProjection(confirmation.RetainedRecord.Entry, evt.FillId);
                confirmedJournals.Add(confirmation.RetainedRecord.Entry);
            }
        }

        _logger.LogDebug(
            "Posted ledger entries for fill {FillId}: {Side} {Quantity} {Symbol} @ {Price}",
            evt.FillId, evt.Side, evt.FilledQuantity, evt.Symbol, evt.FillPrice);
        return LedgerPostingAttempt.Success(confirmedJournals);
    }

    private IReadOnlyList<JournalEntry> BuildCanonicalJournals(
        TradeExecutedEvent evt,
        LedgerPostingSecurityGateResult securityGate)
    {
        if (evt.FilledQuantity <= 0m)
            throw new InvalidDataException($"Fill '{evt.FillId:D}' has non-positive quantity {evt.FilledQuantity}.");
        if (evt.FillPrice <= 0m)
            throw new InvalidDataException($"Fill '{evt.FillId:D}' has non-positive price {evt.FillPrice}.");
        if (evt.Commission < 0m)
            throw new InvalidDataException($"Fill '{evt.FillId:D}' has negative commission {evt.Commission}.");
        if (evt.ContractMultiplier <= 0m)
            throw new InvalidDataException($"Fill '{evt.FillId:D}' has non-positive contract multiplier {evt.ContractMultiplier}.");
        if (evt.Side is not (Sdk.OrderSide.Buy or Sdk.OrderSide.Sell))
            throw new InvalidDataException($"Fill '{evt.FillId:D}' has an unsupported order side.");

        if (evt.AccountingEvidenceVersion == 1)
            return BuildEvidenceJournals(evt, securityGate);
        if (evt.AccountingEvidenceVersion != 0 || evt.AccountingEvidence is not null)
            throw new InvalidDataException($"Fill '{evt.FillId:D}' has an unsupported or inconsistent accounting evidence version.");

        var journals = new List<JournalEntry>(evt.Commission > 0m ? 2 : 1);
        if (!evt.SettlesVariationMargin)
            journals.Add(BuildTradeJournal(evt, securityGate));
        else if (evt.RealizedPnl != 0m)
            journals.Add(BuildVariationMarginJournal(evt, securityGate));
        // A variation-margin open moves no cash (no notional changes hands), so it posts only
        // its commission, if any.
        if (evt.Commission > 0m)
            journals.Add(BuildCommissionJournal(evt, securityGate));

        return journals;
    }

    private IReadOnlyList<JournalEntry> BuildEvidenceJournals(
        TradeExecutedEvent evt,
        LedgerPostingSecurityGateResult securityGate)
    {
        var evidence = evt.AccountingEvidence
            ?? throw new InvalidDataException($"Fill '{evt.FillId:D}' has no authoritative lot accounting evidence and remains pending for reconciliation.");
        var accountId = NormalizeOptional(evt.FinancialAccountId);
        if (!string.Equals(accountId, NormalizeOptional(evidence.FinancialAccountId), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Fill '{evt.FillId:D}' accounting evidence belongs to another financial account.");
        if (evidence.Fees < 0m || evidence.SlippageCost < 0m
            || evidence.ShortCollateralHeld < 0m || evidence.ShortCollateralReleased < 0m)
            throw new InvalidDataException($"Fill '{evt.FillId:D}' accounting evidence has a negative charge or collateral amount.");
        if (evidence.SettlesVariationMargin != evt.SettlesVariationMargin)
            throw new InvalidDataException($"Fill '{evt.FillId:D}' accounting evidence disagrees with its settlement model.");
        if (evidence.QuantityUnit.HasValue != evidence.LotMultiplier.HasValue
            || evidence.QuantityUnit is { } unit && !Enum.IsDefined(unit)
            || evidence.LotMultiplier is <= 0m)
            throw new InvalidDataException($"Fill '{evt.FillId:D}' has inconsistent native quantity evidence.");

        var journals = new List<JournalEntry>(2);
        if (evidence.SettlesVariationMargin)
        {
            if (evidence.Closing is not null || evidence.Opening is not null
                || evidence.ShortCollateralHeld != 0m || evidence.ShortCollateralReleased != 0m)
                throw new InvalidDataException($"Variation-margin fill '{evt.FillId:D}' cannot carry notional security or collateral postings.");
            if (evidence.VariationMarginPnl != evt.RealizedPnl)
                throw new InvalidDataException($"Variation-margin fill '{evt.FillId:D}' has inconsistent settlement evidence.");
            if (evt.RealizedPnl != 0m)
            {
                const string activityType = "trade-variation-margin";
                var description = FormattableString.Invariant(
                    $"Variation margin on {evt.Side} {evt.FilledQuantity} {evt.Symbol} @ {evt.FillPrice:F4}");
                journals.Add(CreateJournal(evt, securityGate, activityType,
                    CreateDeterministicGuid(evt.FillId, activityType, "journal"), description,
                    SecurityTradePostingProjector.VariationMargin(evt.Symbol, evt.RealizedPnl, accountId, _chartOfAccounts)));
            }
        }
        else
        {
            if (evidence.VariationMarginPnl != 0m)
                throw new InvalidDataException($"Fill '{evt.FillId:D}' cannot carry variation-margin income on the notional model.");
            var closing = evidence.Closing;
            var opening = evidence.Opening;
            if (closing is null && opening is null)
                throw new InvalidDataException($"Fill '{evt.FillId:D}' is missing its opening or closing trade facts.");
            if (closing is not null)
            {
                SecurityTradePostingProjector.Validate(closing);
                ValidateLegExecutionValue(evt, closing);
                var expectedKind = evt.Side == Sdk.OrderSide.Buy
                    ? SecurityTradePostingKind.CoverShort : SecurityTradePostingKind.CloseLong;
                if (closing.Kind != expectedKind)
                    throw new InvalidDataException($"Fill '{evt.FillId:D}' has a closing leg inconsistent with its side.");
            }
            if (opening is not null)
            {
                SecurityTradePostingProjector.Validate(opening);
                ValidateLegExecutionValue(evt, opening);
                var expectedKind = evt.Side == Sdk.OrderSide.Buy
                    ? SecurityTradePostingKind.OpenLong : SecurityTradePostingKind.OpenShort;
                if (opening.Kind != expectedKind)
                    throw new InvalidDataException($"Fill '{evt.FillId:D}' has an opening leg inconsistent with its side.");
            }
            if ((closing?.Quantity ?? 0m) + (opening?.Quantity ?? 0m) != evt.FilledQuantity)
                throw new InvalidDataException($"Fill '{evt.FillId:D}' accounting quantities do not match the executed quantity.");
            if (evidence.RealizedPnl != evt.RealizedPnl)
                throw new InvalidDataException($"Fill '{evt.FillId:D}' has inconsistent realized accounting evidence.");
            if (evidence.ShortCollateralHeld != 0m && opening?.Kind != SecurityTradePostingKind.OpenShort)
                throw new InvalidDataException($"Fill '{evt.FillId:D}' cannot hold collateral without a short opening.");
            if (evidence.ShortCollateralReleased != 0m && closing?.Kind != SecurityTradePostingKind.CoverShort)
                throw new InvalidDataException($"Fill '{evt.FillId:D}' cannot release collateral without a short cover.");

            var lines = new List<(LedgerAccount Account, decimal Debit, decimal Credit)>();
            if (closing is not null)
                lines.AddRange(SecurityTradePostingProjector.Project(closing with { LoanRepaid = 0m },
                    SecurityKey(evt, securityGate), accountId, _chartOfAccounts));
            if (opening is not null)
                lines.AddRange(SecurityTradePostingProjector.Project(opening with { BorrowedAmount = 0m },
                    SecurityKey(evt, securityGate), accountId, _chartOfAccounts));
            var description = FormattableString.Invariant(
                $"{(evt.Side == Sdk.OrderSide.Buy ? "Buy" : "Sell")} {evt.FilledQuantity} {evt.Symbol} @ {evt.FillPrice:F4}");
            journals.Add(CreateJournal(evt, securityGate, TradeFillActivityType,
                CreateDeterministicGuid(evt.FillId, TradeFillActivityType, "journal"), description, lines));

            var financing = SecurityTradePostingProjector.MarginFinancing(
                opening?.BorrowedAmount ?? 0m, closing?.LoanRepaid ?? 0m, accountId, _chartOfAccounts);
            if (financing.Count > 0)
            {
                const string activityType = "trade-margin-financing";
                journals.Add(CreateJournal(evt, securityGate, activityType,
                    CreateDeterministicGuid(evt.FillId, activityType, "journal"),
                    $"Margin financing on {evt.Symbol} fill {evt.FillId}", financing));
            }
            var collateral = evidence.ShortCollateralReleased > 0m
                ? SecurityTradePostingProjector.ShortCollateral(evidence.ShortCollateralReleased,
                    release: true, accountId, _chartOfAccounts)
                : SecurityTradePostingProjector.ShortCollateral(evidence.ShortCollateralHeld,
                    release: false, accountId, _chartOfAccounts);
            if (collateral.Count > 0)
            {
                const string activityType = "trade-short-collateral";
                journals.Add(CreateJournal(evt, securityGate, activityType,
                    CreateDeterministicGuid(evt.FillId, activityType, "journal"),
                    $"Short collateral on {evt.Symbol} fill {evt.FillId}", collateral));
            }
        }

        if (evidence.AccruedInterest != 0m || evidence.AccruedInterestRelieved != 0m)
            journals.Add(BuildAccruedInterestJournal(evt, securityGate, evidence, accountId));

        var charges = evt.Commission + evidence.Fees + evidence.SlippageCost;
        if (charges > 0m)
            journals.Add(BuildCommissionJournal(evt, securityGate, charges));
        return journals;
    }

    /// <summary>
    /// Posts the bond accrued interest a face-value fill settled on top of its clean
    /// consideration: a purchase debits Accrued Interest Receivable; a sale relieves the
    /// purchased receivable and books the rest as coupon income earned while held.
    /// </summary>
    private JournalEntry BuildAccruedInterestJournal(
        TradeExecutedEvent evt,
        LedgerPostingSecurityGateResult securityGate,
        TradeFillAccountingEvidence evidence,
        string? accountId)
    {
        if (!evt.UsesFaceValuePercentageOfPar || evidence.SettlesVariationMargin
            || evidence.AccruedInterest <= 0m || evidence.AccruedInterestRelieved < 0m
            || (evt.Side == Sdk.OrderSide.Buy && evidence.AccruedInterestRelieved != 0m))
            throw new InvalidDataException($"Fill '{evt.FillId:D}' has inconsistent bond accrued-interest evidence.");

        const string activityType = "trade-accrued-interest";
        var cashAccount = _chartOfAccounts.Resolve(LedgerAccountRole.Cash, accountId);
        var receivable = LedgerAccounts.AccruedInterestReceivable(SecurityKey(evt, securityGate), accountId);
        var lines = new List<(LedgerAccount Account, decimal Debit, decimal Credit)>();
        if (evt.Side == Sdk.OrderSide.Buy)
        {
            lines.Add((receivable, evidence.AccruedInterest, 0m));
            lines.Add((cashAccount, 0m, evidence.AccruedInterest));
        }
        else
        {
            var income = evidence.AccruedInterest - evidence.AccruedInterestRelieved;
            var couponIncome = _chartOfAccounts.Resolve(LedgerAccountRole.CouponIncome, accountId);
            lines.Add((cashAccount, evidence.AccruedInterest, 0m));
            if (evidence.AccruedInterestRelieved > 0m)
                lines.Add((receivable, 0m, evidence.AccruedInterestRelieved));
            if (income > 0m)
                lines.Add((couponIncome, 0m, income));
            else if (income < 0m)
                lines.Add((couponIncome, -income, 0m));
        }

        return CreateJournal(evt, securityGate, activityType,
            CreateDeterministicGuid(evt.FillId, activityType, "journal"),
            FormattableString.Invariant($"Accrued interest on {evt.Side} {evt.FilledQuantity} {evt.Symbol}"), lines);
    }

    private static void ValidateLegExecutionValue(TradeExecutedEvent evt, SecurityTradePosting leg)
    {
        // Preserve the lot book's multiplication order for each split leg. Comparing their
        // sum to a differently grouped whole-fill product can lose the final decimal quantum.
        var price = evt.UsesFaceValuePercentageOfPar ? evt.FillPrice / 100m : evt.FillPrice;
        var multiplier = evt.UsesFaceValuePercentageOfPar ? 1m : evt.ContractMultiplier;
        var executed = leg.Quantity * price * multiplier;
        // Broker lots state fractional-share values at the scale the ledger can store.
        if (leg.GrossValue != executed
            && leg.GrossValue != decimal.Round(executed, BrokerFillLotBook.LedgerScale, MidpointRounding.AwayFromZero))
            throw new InvalidDataException($"Fill '{evt.FillId:D}' accounting gross value does not match its executed quote and scale.");
    }

    /// <summary>
    /// The trade journal a buy-to-cover fill produced before cover accounting: every buy debited
    /// Securities and credited Cash at gross value, whatever its realized P&amp;L. Returns
    /// <see langword="null"/> for any fill whose journal that change did not alter.
    /// </summary>
    private JournalEntry? BuildPreCoverAccountingTradeJournal(
        TradeExecutedEvent evt,
        LedgerPostingSecurityGateResult securityGate,
        JournalEntry expectedJournal)
        => evt.Side == Sdk.OrderSide.Buy
            && evt.AccountingEvidenceVersion == 0
            && evt.RealizedPnl != 0m
            && !evt.SettlesVariationMargin
            && string.Equals(expectedJournal.Metadata.ActivityType, TradeFillActivityType, StringComparison.Ordinal)
            ? BuildTradeJournal(evt, securityGate, preCoverAccountingShape: true)
            : null;

    private JournalEntry BuildTradeJournal(
        TradeExecutedEvent evt,
        LedgerPostingSecurityGateResult securityGate,
        bool preCoverAccountingShape = false)
    {
        const string activityType = TradeFillActivityType;
        var journalId = CreateDeterministicGuid(evt.FillId, activityType, "journal");
        var description = evt.Side switch
        {
            Sdk.OrderSide.Buy => FormattableString.Invariant(
                $"Buy {evt.FilledQuantity} {evt.Symbol} @ {evt.FillPrice:F4}"),
            Sdk.OrderSide.Sell => FormattableString.Invariant(
                $"Sell {evt.FilledQuantity} {evt.Symbol} @ {evt.FillPrice:F4}"),
            _ => throw new InvalidDataException(
                $"Order side '{evt.Side}' is not supported for fill '{evt.FillId:D}'.")
        };
        var accountId = NormalizeOptional(evt.FinancialAccountId);
        var cashAccount = _chartOfAccounts.Resolve(LedgerAccountRole.Cash, accountId);
        var securitiesAccount = _chartOfAccounts.Resolve(LedgerAccountRole.Securities, accountId, SecurityKey(evt, securityGate));
        var lines = new List<(LedgerAccount Account, decimal Debit, decimal Credit)>();

        if (evt.Side == Sdk.OrderSide.Buy && preCoverAccountingShape)
        {
            lines.Add((securitiesAccount, evt.GrossValue, 0m));
            lines.Add((cashAccount, 0m, evt.GrossValue));
        }
        else if (evt.Side == Sdk.OrderSide.Buy && evt.RealizedPnl > 0m)
        {
            // Buy-to-cover at a gain: the short was opened with Cr Securities at the sale
            // proceeds, so the cover must debit Securities by those proceeds (cash paid plus the
            // gain) for a flat position to leave a zero Securities balance.
            var gainAccount = _chartOfAccounts.Resolve(LedgerAccountRole.RealizedGain, accountId);
            lines.Add((securitiesAccount, evt.GrossValue + evt.RealizedPnl, 0m));
            lines.Add((cashAccount, 0m, evt.GrossValue));
            lines.Add((gainAccount, 0m, evt.RealizedPnl));
        }
        else if (evt.Side == Sdk.OrderSide.Buy && evt.RealizedPnl < 0m)
        {
            // Buy-to-cover at a loss: cash paid exceeds the short-sale proceeds being relieved.
            var lossAccount = _chartOfAccounts.Resolve(LedgerAccountRole.RealizedLoss, accountId);
            var relievedProceeds = evt.GrossValue + evt.RealizedPnl;
            if (relievedProceeds <= 0m)
                throw new InvalidDataException($"Fill '{evt.FillId:D}' has non-positive buy-to-cover proceeds basis {relievedProceeds}.");
            lines.Add((securitiesAccount, relievedProceeds, 0m));
            lines.Add((lossAccount, -evt.RealizedPnl, 0m));
            lines.Add((cashAccount, 0m, evt.GrossValue));
        }
        else if (evt.Side == Sdk.OrderSide.Buy)
        {
            lines.Add((securitiesAccount, evt.GrossValue, 0m));
            lines.Add((cashAccount, 0m, evt.GrossValue));
        }
        else if (evt.RealizedPnl > 0m)
        {
            var gainAccount = _chartOfAccounts.Resolve(LedgerAccountRole.RealizedGain, accountId);
            var costBasis = evt.GrossValue - evt.RealizedPnl;
            if (costBasis <= 0m)
                throw new InvalidDataException($"Fill '{evt.FillId:D}' has non-positive sell cost basis {costBasis}.");
            lines.Add((cashAccount, evt.GrossValue, 0m));
            lines.Add((securitiesAccount, 0m, costBasis));
            lines.Add((gainAccount, 0m, evt.RealizedPnl));
        }
        else if (evt.RealizedPnl < 0m)
        {
            var lossAccount = _chartOfAccounts.Resolve(LedgerAccountRole.RealizedLoss, accountId);
            var costBasis = evt.GrossValue - evt.RealizedPnl;
            lines.Add((cashAccount, evt.GrossValue, 0m));
            lines.Add((lossAccount, -evt.RealizedPnl, 0m));
            lines.Add((securitiesAccount, 0m, costBasis));
        }
        else
        {
            lines.Add((cashAccount, evt.GrossValue, 0m));
            lines.Add((securitiesAccount, 0m, evt.GrossValue));
        }

        return CreateJournal(evt, securityGate, activityType, journalId, description, lines);
    }

    /// <summary>
    /// The cash a variation-margin fill moved: the change since the last settlement on the
    /// contracts it reduced or closed, which the paper book also posts against the futures
    /// settlement account. No securities are bought or sold at notional.
    /// </summary>
    private JournalEntry BuildVariationMarginJournal(
        TradeExecutedEvent evt,
        LedgerPostingSecurityGateResult securityGate)
    {
        const string activityType = "trade-variation-margin";
        var journalId = CreateDeterministicGuid(evt.FillId, activityType, "journal");
        var description = FormattableString.Invariant(
            $"Variation margin on {evt.Side} {evt.FilledQuantity} {evt.Symbol} @ {evt.FillPrice:F4}");
        var accountId = NormalizeOptional(evt.FinancialAccountId);
        var cashAccount = _chartOfAccounts.Resolve(LedgerAccountRole.Cash, accountId);
        var settlementAccount = _chartOfAccounts.Resolve(LedgerAccountRole.FuturesMtmSettlement, accountId, evt.Symbol);
        var amount = Math.Abs(evt.RealizedPnl);
        IReadOnlyList<(LedgerAccount Account, decimal Debit, decimal Credit)> lines = evt.RealizedPnl > 0m
            ? [(cashAccount, amount, 0m), (settlementAccount, 0m, amount)]
            : [(settlementAccount, amount, 0m), (cashAccount, 0m, amount)];
        return CreateJournal(evt, securityGate, activityType, journalId, description, lines);
    }

    private JournalEntry BuildCommissionJournal(
        TradeExecutedEvent evt,
        LedgerPostingSecurityGateResult securityGate,
        decimal? totalCharges = null)
    {
        const string activityType = "trade-commission";
        var journalId = CreateDeterministicGuid(evt.FillId, activityType, "journal");
        var description = $"Commission on {evt.Symbol} fill {evt.FillId}";
        var accountId = NormalizeOptional(evt.FinancialAccountId);
        return CreateJournal(
            evt,
            securityGate,
            activityType,
            journalId,
            description,
            SecurityTradePostingProjector.Commission(totalCharges ?? evt.Commission, accountId, _chartOfAccounts));
    }

    private JournalEntry CreateJournal(
        TradeExecutedEvent evt,
        LedgerPostingSecurityGateResult securityGate,
        string activityType,
        Guid journalId,
        string description,
        IReadOnlyList<(LedgerAccount Account, decimal Debit, decimal Credit)> amounts)
    {
        var scope = evt.LedgerScope;
        // Securities lines also name their instrument, as the correction workbench does, so a reversal
        // prepared there is the exact inverse of the fill.
        var dimensions = scope is null ? null : new LedgerLineDimensionSet(FundId: scope.FundId, EntityId: scope.EntityId);
        var instrumentDimensions = dimensions is null ? null : dimensions with { InstrumentId = securityGate.SecurityId };
        var lines = amounts
            .Select((line, index) => new LedgerEntry(
                CreateDeterministicGuid(evt.FillId, activityType, $"line:{index}"),
                journalId,
                evt.OccurredAt,
                line.Account,
                line.Debit,
                line.Credit,
                description,
                line.Account.Symbol is null ? dimensions : instrumentDimensions,
                scope is null ? null : new LedgerEntryCurrency(scope.Currency, scope.Currency, line.Debit, line.Credit, 1m)))
            .ToArray();
        var metadata = BuildPostingMetadata(evt, securityGate, activityType, lines);
        if (activityType == TradeFillActivityType && evt.AccountingEvidence is
            { QuantityUnit: { } unit, LotMultiplier: { } multiplier } evidence)
        {
            var postings = new[] { evidence.Closing, evidence.Opening }
                .Where(static posting => posting is not null).Select(static posting => posting!).ToArray();
            metadata = SecurityTradePositionEvidence.WithPostings(metadata, postings, unit, multiplier);
        }
        var entry = new JournalEntry(journalId, evt.OccurredAt, description, lines, metadata);
        return activityType == TradeFillActivityType
            ? LedgerCashFlowAttribution.WithClassifiedActivity(entry, LedgerCashFlowCategory.Investing, "Security trade")
            : entry;
    }

    private LedgerJournalEntryWrite BuildDurableWrite(
        TradeExecutedEvent evt,
        JournalEntry entry)
    {
        var activityType = entry.Metadata.ActivityType
            ?? throw new InvalidDataException("Trade-fill journal activity type is required.");
        var commandId = CreateDeterministicGuid(evt.FillId, activityType, "command");
        var sourceEventId = CreateDeterministicGuid(evt.FillId, activityType, "source-event");
        return new LedgerJournalEntryWrite(
            entry,
            _postingContext.AggregateId,
            _postingContext.PeriodId,
            CommandId: commandId,
            CorrelationId: evt.FillId,
            AccountingBasis: AccountingBasisKindDto.Primary,
            AccountingPolicyId: _postingContext.AccountingPolicyId,
            AccountingPolicyVersion: _postingContext.AccountingPolicyVersion,
            RuleId: $"execution.{activityType}",
            RuleVersion: "1",
            SourceEventId: sourceEventId,
            PostingKind: LedgerPostingKindDto.Originating,
            PostingCommand: new AccountingPostingCommandDto(
                commandId,
                _postingContext.AggregateId,
                _postingContext.PeriodId,
                DateOnly.FromDateTime(evt.OccurredAt.UtcDateTime),
                evt.OccurredAt,
                entry.Metadata.IdempotencyKey!,
                AccountingPostingIntentDto.Originating,
                SourceEventId: sourceEventId,
                CorrelationId: evt.FillId,
                CausationId: commandId,
                ExpectedVersion: _postingContext.ExpectedPeriodVersion,
                SourceEventType: activityType,
                ApprovalState: AccountingPostingApprovalStateDto.NotRequired,
                OperatorRationale: "Governed OMS execution report accepted for ledger posting.",
                Evidence:
                [
                    new AccountingPostingEvidenceReferenceDto(
                        $"execution-fill:{evt.FillId:D}:{activityType}",
                        $"evidence://execution/fills/{evt.FillId:D}/{activityType}",
                        AccountingPostingEvidenceKindDto.Source,
                        "OrderManagementSystem",
                        evt.OccurredAt,
                        "execution-ledger-consumer",
                        SubjectId: evt.OrderId,
                        Description: "Authoritative execution report and Security Master gate result.")
                ],
                ActionOrigin: OperationsActionOriginDto.HumanOperator,
                LedgerBookId: _postingContext.LedgerBookId),
            LedgerBookId: _postingContext.LedgerBookId);
    }

    private async Task<LedgerPostingSecurityGateResult> EvaluateSecurityMasterPostingGateAsync(
        TradeExecutedEvent evt,
        CancellationToken ct)
    {
        if (_securityValidationGate is null)
        {
            return _requireSecurityMasterPostingGate
                ? LedgerPostingSecurityGateResult.Blocked("Security Master validation gate is not configured.")
                : LedgerPostingSecurityGateResult.Allowed(null, "not-configured", []);
        }

        var validation = await _securityValidationGate
            .ValidateSymbolAsync(
                evt.Symbol,
                SecurityValidationWorkflowDto.LedgerPosting,
                workflowReference: evt.FillId.ToString("N"),
                actor: "ledger-posting-consumer",
                persistSnapshot: false,
                ct)
            .ConfigureAwait(false);

        var issueCodes = validation.Report.Issues.Select(static issue => issue.Code).ToArray();
        if (!validation.IsResolved || validation.SecurityId is null)
        {
            return LedgerPostingSecurityGateResult.Blocked(
                $"Security Master identity is unresolved for symbol '{evt.Symbol}'. Issues={string.Join(",", issueCodes)}");
        }

        if (validation.IsBlocked || validation.Report.HasBlockingIssues)
        {
            return LedgerPostingSecurityGateResult.Blocked(
                $"Security Master validation blocked ledger posting. Issues={string.Join(",", issueCodes)}");
        }

        return LedgerPostingSecurityGateResult.Allowed(
            validation.SecurityId,
            validation.Report.Scope,
            issueCodes);
    }

    private JournalEntryMetadata BuildPostingMetadata(
        TradeExecutedEvent evt,
        LedgerPostingSecurityGateResult securityGate,
        string activityType,
        IReadOnlyList<LedgerEntry> lines)
    {
        var securityId = securityGate.SecurityId
            ?? throw new InvalidDataException($"Fill '{evt.FillId:D}' has no resolved Security Master identity.");
        Guid? orderId = Guid.TryParse(evt.OrderId, out var parsedOrderId) ? parsedOrderId : null;
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["securityMaster.workflow"] = SecurityValidationWorkflowDto.LedgerPosting.ToString(),
            ["securityMaster.scope"] = securityGate.ValidationScope,
            ["securityMaster.gate"] = "resolved-approved-mapped",
            ["securityMaster.issueCodes"] = string.Join(",", securityGate.IssueCodes),
            ["source.orderId"] = evt.OrderId,
            ["ledgerPosting.scope"] = _postingScope,
            ["tradeFill.side"] = evt.Side.ToString(),
            ["tradeFill.quantity"] = FormatDecimal(evt.FilledQuantity),
            ["tradeFill.price"] = FormatDecimal(evt.FillPrice),
            ["tradeFill.commission"] = FormatDecimal(evt.Commission),
            ["tradeFill.realizedPnl"] = FormatDecimal(evt.RealizedPnl),
            ["tradeFill.newCash"] = FormatDecimal(evt.NewCash),
            ["tradeFill.fingerprint"] = BuildEconomicFingerprint(
                evt,
                securityId,
                activityType,
                lines)
        };

        if (evt.Origin is { } origin && origin.Matches(evt))
        {
            tags["source.executionScope"] = origin.ExecutionScope;
            tags["source.attemptId"] = origin.AttemptId.ToString("N");
            tags["source.reportHash"] = origin.ReportHash;
            tags["source.orderId"] = origin.OrderId;
        }
        if (evt.AccountingEvidenceVersion == 1)
        {
            tags["tradeFill.accountingEvidenceVersion"] = "1";
            tags["tradeFill.accountingEvidence"] = BuildAccountingEvidenceFingerprint(evt.AccountingEvidence!);
            // The handoff WAL can compact acknowledged fills. Retain the inspectable source
            // facts with the immutable journal, not only the digest used for replay comparison.
            tags["tradeFill.accountingEvidence.v1"] = BuildAccountingEvidenceSource(evt.AccountingEvidence!);
        }

        if (evt.LedgerScope is { } scope)
        {
            // The governed ledger accepts an instrument only with this evidence. The lot book checked
            // that the security was active and retained its version, so a replay writes the same tags.
            var symbol = evt.Symbol.Trim();
            tags["securityMasterProvenance"] = $"security-master:{securityId:N};server-resolved:true;status:Active;version:{scope.SecurityVersion.ToString(CultureInfo.InvariantCulture)}";
            tags["securityMasterLineage"] = $"{symbol}:{securityId:N}:ledger-map:execution:{symbol}:{securityId:N}:sm-approval:security-master-active:{securityId:N}:security-status:Active";
        }

        if (string.Equals(activityType, TradeFillActivityType, StringComparison.Ordinal))
        {
            // Preserve the original local identity tag for exact journal replay. The statement
            // projection reads the broker activity ID when the provider supplied it for this fill.
            // Order IDs recur across partial fills. Settlement dates require existing evidence.
            tags[ReconciliationQuantityTag] = FormatDecimal(evt.FilledQuantity);
            tags[ReconciliationExternalTransactionIdTag] = evt.FillId.ToString("D");
            if (NormalizeOptional(evt.BrokerActivityId) is { } brokerActivityId)
                tags["brokerActivityId"] = brokerActivityId;
        }

        if (NormalizeOptional(evt.RunId) is { } runId)
        {
            tags[TradeFillCashFlowReplayCompatibility.StrategyRunIdTag] = runId;
        }
        if (evt.GetValidatedAccountingRunId() is { } accountingRunId)
            tags[LedgerQuery.AccountingRunIdTag] = accountingRunId;
        foreach (var pair in Meridian.Contracts.Operations.MarketDataInputEvidenceTags.ToTags(evt.MarketDataEvidence))
            tags[pair.Key] = pair.Value;
        if (evt.MarketDataEvidence is { Count: > 0 } && evt.AccountingEvidence?.Closing is not null)
            tags["marketData.coverage"] = "position-history-conservative";

        return new JournalEntryMetadata(
            ActivityType: activityType,
            Symbol: evt.Symbol,
            SecurityId: securityId,
            OrderId: orderId,
            FillId: evt.FillId,
            StrategyId: NormalizeOptional(evt.StrategyId),
            LedgerBook: _postingContext.LedgerBookId.ToString("D"),
            FinancialAccountId: NormalizeOptional(evt.FinancialAccountId),
            EffectiveDate: DateOnly.FromDateTime(evt.OccurredAt.UtcDateTime),
            IdempotencyKey: $"execution:{_postingScope}:{evt.FillId:D}:{activityType}",
            Tags: tags);
    }

    private string BuildEconomicFingerprint(
        TradeExecutedEvent evt,
        Guid securityId,
        string activityType,
        IReadOnlyList<LedgerEntry> lines)
    {
        var canonical = new StringBuilder(512);
        AppendCanonical(canonical, "v1");
        AppendCanonical(canonical, _postingScope);
        AppendCanonical(canonical, _postingContext.AggregateId.ToString("D"));
        AppendCanonical(canonical, _postingContext.PeriodId.ToString("D"));
        AppendCanonical(canonical, _postingContext.LedgerBookId.ToString("D"));
        AppendCanonical(canonical, evt.FillId.ToString("D"));
        AppendCanonical(canonical, evt.OrderId);
        AppendCanonical(canonical, evt.Symbol.Trim().ToUpperInvariant());
        AppendCanonical(canonical, evt.Side.ToString());
        AppendCanonical(canonical, FormatDecimal(evt.FilledQuantity));
        AppendCanonical(canonical, FormatDecimal(evt.FillPrice));
        AppendCanonical(canonical, FormatDecimal(evt.Commission));
        AppendCanonical(canonical, FormatDecimal(evt.RealizedPnl));
        AppendCanonical(canonical, FormatDecimal(evt.NewCash));
        AppendCanonical(canonical, evt.OccurredAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        AppendCanonical(canonical, NormalizeOptional(evt.FinancialAccountId));
        AppendCanonical(canonical, securityId.ToString("D"));
        AppendCanonical(canonical, activityType);
        if (evt.AccountingEvidenceVersion == 1)
        {
            AppendCanonical(canonical, "accounting-evidence-v1");
            AppendCanonical(canonical, BuildAccountingEvidenceFingerprint(evt.AccountingEvidence!));
        }
        foreach (var line in lines)
        {
            AppendCanonical(canonical, ((int)line.Account.AccountType).ToString(CultureInfo.InvariantCulture));
            AppendCanonical(canonical, line.Account.Name);
            AppendCanonical(canonical, line.Account.Symbol?.Trim().ToUpperInvariant());
            AppendCanonical(canonical, NormalizeOptional(line.Account.FinancialAccountId));
            AppendCanonical(canonical, FormatDecimal(line.Debit));
            AppendCanonical(canonical, FormatDecimal(line.Credit));
        }

        // Deliberately NOT routed through Sha256Digest (which lowercases): this canonical fill
        // hash participates in posting dedupe/verification against retained records, so changing
        // its casing would break recognition of previously posted fills (#2691).
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }

    private Guid CreateDeterministicGuid(Guid fillId, string activityType, string purpose)
    {
        var canonical = string.Join("|", _postingScope, fillId.ToString("D"), activityType, purpose);
        Span<byte> hash = stackalloc byte[32];
        Sha256Digest.ComputeBytes(Encoding.UTF8.GetBytes(canonical), hash);
        Span<byte> guidBytes = stackalloc byte[16];
        hash[..16].CopyTo(guidBytes);
        guidBytes[7] = (byte)((guidBytes[7] & 0x0F) | 0x50);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
        return new Guid(guidBytes);
    }

    private void UpdateProjection(JournalEntry expected, Guid fillId)
    {
        if (_projectionLedger is null)
            return;

        var activityType = expected.Metadata.ActivityType ?? "unknown";
        var retained = _projectionLedger
            .GetJournalEntries(new LedgerQuery(FillId: fillId, ActivityType: activityType))
            .Where(entry => entry.Metadata.Tags is not null
                && entry.Metadata.Tags.TryGetValue("ledgerPosting.scope", out var scope)
                && string.Equals(scope, _postingScope, StringComparison.Ordinal))
            .ToArray();
        if (retained.Length > 1)
        {
            throw new InvalidDataException(
                $"Projection contains multiple '{activityType}' journals for fill '{fillId:D}' in scope '{_postingScope}'.");
        }

        if (retained.Length == 1)
        {
            EnsureCanonicalJournalMatches(expected, retained[0], fillId, activityType);
            return;
        }

        _projectionLedger.Post(expected);
    }

    // Times and amounts are compared at the precision the store keeps: a broker reports finer times.
    private static void EnsureCanonicalJournalMatches(
        JournalEntry expected,
        JournalEntry retained,
        Guid fillId,
        string activityType)
    {
        var matches = expected.JournalEntryId == retained.JournalEntryId
            && LedgerRetainedValueComparison.TimestampsMatch(retained.Timestamp, expected.Timestamp)
            && string.Equals(expected.Description, retained.Description, StringComparison.Ordinal)
            && MetadataMatches(expected.Metadata, retained.Metadata)
            && expected.Lines.Count == retained.Lines.Count;
        if (matches)
        {
            for (var index = 0; index < expected.Lines.Count; index++)
            {
                var expectedLine = expected.Lines[index];
                var retainedLine = retained.Lines[index];
                if (expectedLine.EntryId != retainedLine.EntryId
                    || expectedLine.JournalEntryId != retainedLine.JournalEntryId
                    || !LedgerRetainedValueComparison.TimestampsMatch(retainedLine.Timestamp, expectedLine.Timestamp)
                    || !LedgerSecurityKeyMigration.IsRetainedEquivalent(expectedLine.Account, retainedLine.Account)
                    || !LedgerRetainedValueComparison.AmountsMatch(retainedLine.Debit, expectedLine.Debit)
                    || !LedgerRetainedValueComparison.AmountsMatch(retainedLine.Credit, expectedLine.Credit)
                    || !string.Equals(expectedLine.Description, retainedLine.Description, StringComparison.Ordinal)
                    || !DimensionsMatch(expectedLine.Dimensions, retainedLine.Dimensions))
                {
                    matches = false;
                    break;
                }
            }
        }

        if (!matches)
        {
            throw new InvalidDataException(
                $"Retained '{activityType}' journal for fill '{fillId:D}' does not match the canonical economic fingerprint and ordered lines.");
        }
    }

    // The record's own equality compares its external dimensions by reference, so a set read back from
    // a database never equals the one that was posted.
    private static bool DimensionsMatch(LedgerLineDimensionSet? expected, LedgerLineDimensionSet? retained)
        => expected is null || retained is null
            ? expected is null && retained is null
            : expected with { ExternalGlDimensions = retained.ExternalGlDimensions } == retained
                && TagsMatch(expected.ExternalGlDimensions, retained.ExternalGlDimensions);

    private static bool MetadataMatches(JournalEntryMetadata expected, JournalEntryMetadata retained)
    {
        expected = expected.Normalize();
        retained = retained.Normalize();
        return string.Equals(expected.ActivityType, retained.ActivityType, StringComparison.Ordinal)
            && string.Equals(expected.Symbol, retained.Symbol, StringComparison.Ordinal)
            && expected.SecurityId == retained.SecurityId
            && expected.OrderId == retained.OrderId
            && expected.FillId == retained.FillId
            && string.Equals(expected.ProjectId, retained.ProjectId, StringComparison.Ordinal)
            && string.Equals(expected.LedgerBook, retained.LedgerBook, StringComparison.Ordinal)
            && expected.LedgerView == retained.LedgerView
            && string.Equals(expected.ScenarioId, retained.ScenarioId, StringComparison.Ordinal)
            && string.Equals(expected.StrategyId, retained.StrategyId, StringComparison.Ordinal)
            && string.Equals(expected.FinancialAccountId, retained.FinancialAccountId, StringComparison.Ordinal)
            && string.Equals(expected.CounterpartyAccountId, retained.CounterpartyAccountId, StringComparison.Ordinal)
            && string.Equals(expected.Institution, retained.Institution, StringComparison.Ordinal)
            && expected.EffectiveDate == retained.EffectiveDate
            && string.Equals(expected.IdempotencyKey, retained.IdempotencyKey, StringComparison.Ordinal)
            && string.Equals(expected.FundEventId, retained.FundEventId, StringComparison.Ordinal)
            && string.Equals(expected.FundEventType, retained.FundEventType, StringComparison.Ordinal)
            && string.Equals(expected.CapitalAccountId, retained.CapitalAccountId, StringComparison.Ordinal)
            && string.Equals(expected.InvestorId, retained.InvestorId, StringComparison.Ordinal)
            && string.Equals(expected.PaymentIntentId, retained.PaymentIntentId, StringComparison.Ordinal)
            && string.Equals(expected.SettlementReference, retained.SettlementReference, StringComparison.Ordinal)
            && TagsMatch(expected.Tags, WithoutStoreReceipt(retained.Tags))
            && expected.EvidenceReferences.SequenceEqual(retained.EvidenceReferences);
    }

    /// <summary>
    /// Drops the control decision the governed store stamps on every journal it appends. A fill cannot
    /// predict it, and the store refuses any journal that arrives with one.
    /// </summary>
    private static IReadOnlyDictionary<string, string>? WithoutStoreReceipt(IReadOnlyDictionary<string, string>? tags)
        => tags?.Where(static pair => !string.Equals(pair.Key, "controls.eligibility", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.OrdinalIgnoreCase);

    private static bool TagsMatch(
        IReadOnlyDictionary<string, string>? expected,
        IReadOnlyDictionary<string, string>? retained)
    {
        var expectedTags = expected ?? new Dictionary<string, string>();
        var retainedTags = retained ?? new Dictionary<string, string>();
        if (expectedTags.Count != retainedTags.Count)
            return false;

        return expectedTags.All(pair => retainedTags.TryGetValue(pair.Key, out var value)
            && string.Equals(pair.Value, value, StringComparison.Ordinal));
    }

    private static void AppendCanonical(StringBuilder builder, string? value)
    {
        value ??= string.Empty;
        builder.Append(value.Length.ToString(CultureInfo.InvariantCulture));
        builder.Append(':');
        builder.Append(value);
        builder.Append('|');
    }

    private static string BuildAccountingEvidenceSource(TradeFillAccountingEvidence evidence)
    {
        static decimal Number(decimal value) => decimal.Parse(
            FormatDecimal(value), NumberStyles.Float, CultureInfo.InvariantCulture);
        static SecurityTradePosting? Leg(SecurityTradePosting? value) => value is null ? null : value with
        {
            Quantity = Number(value.Quantity),
            GrossValue = Number(value.GrossValue),
            CarryingValue = value.CarryingValue is { } basis ? Number(basis) : null,
            BorrowedAmount = Number(value.BorrowedAmount),
            LoanRepaid = Number(value.LoanRepaid)
        };
        var canonical = evidence with
        {
            Closing = Leg(evidence.Closing),
            Opening = Leg(evidence.Opening),
            Fees = Number(evidence.Fees),
            SlippageCost = Number(evidence.SlippageCost),
            ShortCollateralHeld = Number(evidence.ShortCollateralHeld),
            ShortCollateralReleased = Number(evidence.ShortCollateralReleased),
            VariationMarginPnl = Number(evidence.VariationMarginPnl),
            LotMultiplier = evidence.LotMultiplier is { } multiplier ? Number(multiplier) : null,
            FinancialAccountId = NormalizeOptional(evidence.FinancialAccountId)?.ToUpperInvariant()
        };
        return JsonSerializer.Serialize(canonical, ExecutionJsonContext.Default.TradeFillAccountingEvidence);
    }

    private static string BuildAccountingEvidenceFingerprint(TradeFillAccountingEvidence evidence)
    {
        var canonical = new StringBuilder();
        void Leg(SecurityTradePosting? posting)
        {
            AppendCanonical(canonical, posting is null ? "absent" : "present");
            if (posting is null)
                return;
            AppendCanonical(canonical, ((int)posting.Kind).ToString(CultureInfo.InvariantCulture));
            AppendCanonical(canonical, FormatDecimal(posting.Quantity));
            AppendCanonical(canonical, FormatDecimal(posting.GrossValue));
            AppendCanonical(canonical, posting.CarryingValue is { } carrying ? FormatDecimal(carrying) : "absent");
            AppendCanonical(canonical, FormatDecimal(posting.BorrowedAmount));
            AppendCanonical(canonical, FormatDecimal(posting.LoanRepaid));
        }

        AppendCanonical(canonical, "accounting-evidence-v1");
        Leg(evidence.Closing);
        Leg(evidence.Opening);
        AppendCanonical(canonical, FormatDecimal(evidence.Fees));
        AppendCanonical(canonical, FormatDecimal(evidence.SlippageCost));
        AppendCanonical(canonical, FormatDecimal(evidence.ShortCollateralHeld));
        AppendCanonical(canonical, FormatDecimal(evidence.ShortCollateralReleased));
        AppendCanonical(canonical, evidence.SettlesVariationMargin ? "variation-margin" : "notional");
        AppendCanonical(canonical, FormatDecimal(evidence.VariationMarginPnl));
        AppendCanonical(canonical, NormalizeOptional(evidence.FinancialAccountId)?.ToUpperInvariant());
        if (evidence.QuantityUnit.HasValue || evidence.LotMultiplier.HasValue)
        {
            AppendCanonical(canonical, "native-quantity-v1");
            AppendCanonical(canonical, evidence.QuantityUnit?.ToString());
            AppendCanonical(canonical, evidence.LotMultiplier is { } multiplier ? FormatDecimal(multiplier) : "absent");
        }
        return Convert.ToHexString(Sha256Digest.ComputeBytesUtf8(canonical.ToString()));
    }

    private static string FormatDecimal(decimal value)
        => value.ToString("G29", CultureInfo.InvariantCulture);

    /// <summary>
    /// Per-security accounts are keyed by the Security Master identity the posting gate resolved
    /// (Security Master review F2); the fill ticker is kept for display only.
    /// </summary>
    private static LedgerSecurityKey SecurityKey(TradeExecutedEvent evt, LedgerPostingSecurityGateResult securityGate)
        => LedgerSecurityKey.Resolved(
            securityGate.SecurityId
                ?? throw new InvalidDataException($"Fill '{evt.FillId:D}' has no resolved Security Master identity."),
            evt.Symbol);

    private sealed record LedgerPostingSecurityGateResult(
        bool CanPost,
        Guid? SecurityId,
        string ValidationScope,
        IReadOnlyList<string> IssueCodes,
        string Reason)
    {
        public static LedgerPostingSecurityGateResult Allowed(
            Guid? securityId,
            string validationScope,
            IReadOnlyList<string> issueCodes)
            => new(true, securityId, validationScope, issueCodes, string.Empty);

        public static LedgerPostingSecurityGateResult Blocked(string reason)
            => new(false, null, "SecurityMasterResolution", [], reason);
    }

    private sealed record LedgerPostingAttempt(bool Posted, string? Failure, IReadOnlyList<TradeFillConfirmedComponent> Components)
    {
        public static LedgerPostingAttempt Success(IEnumerable<JournalEntry> entries) => new(true, null, entries.Select(TradeFillConfirmedComponent.From).ToArray());

        public static LedgerPostingAttempt Failed(string failure) => new(false, failure, []);
    }
}
