using System.Runtime.ExceptionServices;
using Meridian.Core.Logging;
using Meridian.Core.Resilience;
using Serilog;

namespace Meridian.Infrastructure.Resilience;

/// <summary>
/// Coordinates a provider connection as one transport-neutral lifecycle transaction.
/// The transaction is not considered connected until every caller-supplied initialization
/// step (for example authentication and subscription replay) has completed successfully.
/// </summary>
public sealed partial class ProviderConnectionSupervisor : IAsyncDisposable
{
    /// <summary>Reconnect until the connection succeeds, is stopped, or fails in a way a retry cannot fix.</summary>
    public const int UnlimitedReconnectAttempts = -1;

    /// <summary>Failed attempts after which an unlimited reconnect reports <c>Failed</c> by default.</summary>
    public const int DefaultAttemptsBeforeFailed = 10;

    private static readonly TimeSpan DefaultDisposeTimeout = TimeSpan.FromSeconds(10);
    private readonly object _sync = new();
    private readonly object _disposeSync = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly SemaphoreSlim _disconnectGate = new(1, 1);
    private readonly string _providerName;
    private readonly int _maxReconnectAttempts;
    private readonly int _attemptsBeforeFailed;
    private readonly TimeSpan _retryBaseDelay;
    private readonly TimeSpan _maxRetryDelay;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly ILogger _log;

    private CancellationTokenSource? _lifetimeCts;
    private Task<bool>? _reconnectTask;
    private ProviderConnectionLifecycleState _lifecycleState = ProviderConnectionLifecycleState.Configured;
    private bool _isReconnecting;
    private bool _reconnectEnabled;
    private bool _stopping;
    private bool _disposed;
    private int _reconnectAttempts;
    private DateTimeOffset? _lastConnectedAt;
    private DateTimeOffset? _lastDisconnectedAt;
    private DateTimeOffset? _lastReconnectAttemptAt;
    private string? _lastError;
    private ProviderFailureKind? _lastFailureKind;
    private Task? _disposeTask;
    private long _connectionAttemptId;
    private bool _initializationActive;
    private Exception? _initializationFailure;

    /// <summary>
    /// Raised whenever lifecycle or failure diagnostics change.
    /// </summary>
    public event Action<ProviderConnectionSupervisorSnapshot>? StateChanged;

    /// <summary>
    /// Creates a supervisor for a provider connection.
    /// </summary>
    /// <param name="providerName">Provider name used in logs.</param>
    /// <param name="maxReconnectAttempts">Attempts before reconnecting stops for good: zero never
    /// reconnects, <see cref="UnlimitedReconnectAttempts"/> never stops.</param>
    /// <param name="retryBaseDelay">Delay before the first attempt; it doubles per attempt.</param>
    /// <param name="maxRetryDelay">Upper bound of the delay, before jitter.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="attemptsBeforeFailed">With unlimited attempts, the number of failed attempts after
    /// which the connection is reported as <c>Failed</c> (which triggers failover) while it keeps
    /// retrying. A finite limit reports <c>Failed</c> when the limit is used up.</param>
    public ProviderConnectionSupervisor(
        string providerName,
        int maxReconnectAttempts,
        TimeSpan retryBaseDelay,
        TimeSpan maxRetryDelay,
        ILogger? logger = null,
        int attemptsBeforeFailed = DefaultAttemptsBeforeFailed)
        : this(
            providerName,
            maxReconnectAttempts,
            retryBaseDelay,
            maxRetryDelay,
            static (delay, cancellationToken) => Task.Delay(delay, cancellationToken),
            logger,
            attemptsBeforeFailed)
    {
    }

    internal ProviderConnectionSupervisor(
        string providerName,
        int maxReconnectAttempts,
        TimeSpan retryBaseDelay,
        TimeSpan maxRetryDelay,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        ILogger? logger = null,
        int attemptsBeforeFailed = DefaultAttemptsBeforeFailed)
    {
        if (string.IsNullOrWhiteSpace(providerName))
            throw new ArgumentException("Provider name is required.", nameof(providerName));
        if (maxReconnectAttempts < UnlimitedReconnectAttempts)
            throw new ArgumentOutOfRangeException(nameof(maxReconnectAttempts));
        ArgumentOutOfRangeException.ThrowIfLessThan(attemptsBeforeFailed, 1);
        if (retryBaseDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retryBaseDelay));
        if (maxRetryDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxRetryDelay));

        _providerName = providerName;
        _maxReconnectAttempts = maxReconnectAttempts;
        _attemptsBeforeFailed = attemptsBeforeFailed;
        _retryBaseDelay = retryBaseDelay;
        _maxRetryDelay = maxRetryDelay;
        _delayAsync = delayAsync ?? throw new ArgumentNullException(nameof(delayAsync));
        _log = logger ?? LoggingSetup.ForContext<ProviderConnectionSupervisor>();
    }

    /// <summary>
    /// Gets whether the complete provider connection transaction is established.
    /// </summary>
    public bool IsConnected
    {
        get
        {
            lock (_sync)
                return _lifecycleState == ProviderConnectionLifecycleState.Connected;
        }
    }

    /// <summary>
    /// Gets whether the single supervised reconnect operation is active.
    /// </summary>
    public bool IsReconnecting
    {
        get
        {
            lock (_sync)
                return _isReconnecting;
        }
    }

    /// <summary>
    /// Gets the current lifecycle state.
    /// </summary>
    public ProviderConnectionLifecycleState LifecycleState
    {
        get
        {
            lock (_sync)
                return _lifecycleState;
        }
    }

    /// <summary>
    /// Gets a safe immutable snapshot of supervisor state.
    /// </summary>
    public ProviderConnectionSupervisorSnapshot GetSnapshot()
    {
        lock (_sync)
            return CreateSnapshotLocked(DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Runs the complete initial connection transaction. Connected is published only
    /// after the transaction returns successfully. While a reconnect is running, this starts a new
    /// attempt at once and returns or throws that attempt's result; the reconnect goes on.
    /// </summary>
    public Task ConnectAsync(
        Func<CancellationToken, Task> connectTransaction,
        CancellationToken ct = default)
        => ConnectAsync(connectTransaction, cleanupRejectedInitialization: null, ct);

    internal async Task ConnectAsync(
        Func<CancellationToken, Task> connectTransaction,
        Func<Task>? cleanupRejectedInitialization,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectTransaction);

        if (await TryJoinReconnectAttemptAsync(ct).ConfigureAwait(false))
            return;

        await _operationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CancellationToken lifetimeToken;
            ProviderConnectionSupervisorSnapshot snapshot;

            lock (_sync)
            {
                ThrowIfDisposedLocked();

                if (_lifecycleState == ProviderConnectionLifecycleState.Connected)
                    return;
                if (_stopping)
                    throw new InvalidOperationException($"{_providerName} connection is stopping.");

                lifetimeToken = EnsureLifetimeLocked();
                _reconnectEnabled = false;
                _connectFailureIsRetryable = false;
                _reconnectAttempts = 0;
                _lastError = null;
                _lastFailureKind = null;
                _lifecycleState = ProviderConnectionLifecycleState.Connecting;
                BeginInitializationLocked();
                snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
            }

            Publish(snapshot);

            using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken, ct);
            var transactionCompleted = false;
            try
            {
                await connectTransaction(operationCts.Token).ConfigureAwait(false);
                transactionCompleted = true;

                lock (_sync)
                {
                    operationCts.Token.ThrowIfCancellationRequested();
                    if (_stopping)
                        throw new OperationCanceledException(lifetimeToken);

                    ThrowIfInitializationFailedLocked();
                    _initializationActive = false;

                    _lastConnectedAt = DateTimeOffset.UtcNow;
                    _lastError = null;
                    _lastFailureKind = null;
                    _reconnectEnabled = true;
                    _lifecycleState = ProviderConnectionLifecycleState.Connected;
                    snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
                }

                Publish(snapshot);
            }
            catch (Exception ex)
            {
                var initializationFailure = EndInitialization();
                // The caller can cancel between a successful transaction and publication.
                // An explicit disconnect owns its own transport cleanup.
                if (transactionCompleted && (initializationFailure != null || ct.IsCancellationRequested))
                    await CleanupRejectedInitializationAsync(cleanupRejectedInitialization).ConfigureAwait(false);

                if (operationCts.IsCancellationRequested)
                {
                    var cancellation = ex as OperationCanceledException ?? new OperationCanceledException(operationCts.Token);
                    RecordConnectCancellation(cancellation);
                    ExceptionDispatchInfo.Capture(cancellation).Throw();
                }
                if (initializationFailure != null)
                {
                    RecordTerminalFailure(initializationFailure);
                    ExceptionDispatchInfo.Capture(initializationFailure).Throw();
                }
                if (ex is OperationCanceledException cancelled)
                    RecordConnectCancellation(cancelled);
                else
                    RecordTerminalFailure(ex);
                throw;
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>
    /// Runs one single-flight reconnect cycle. Each attempt includes the full
    /// caller-supplied transaction, so authentication or replay failures consume an attempt.
    /// The cycle ends when an attempt succeeds, the caller or a disconnect cancels it, a failure
    /// cannot be fixed by retrying, or a finite attempt limit is used up.
    /// Concurrent callers join the same tracked operation.
    /// </summary>
    public Task<bool> ReconnectAsync(
        Func<CancellationToken, Task> reconnectTransaction,
        CancellationToken ct = default)
        => ReconnectAsync(reconnectTransaction, cleanupRejectedInitialization: null, ct);

    internal Task<bool> ReconnectAsync(
        Func<CancellationToken, Task> reconnectTransaction,
        Func<Task>? cleanupRejectedInitialization,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reconnectTransaction);

        Task<bool> reconnectTask;
        ProviderConnectionSupervisorSnapshot snapshot;

        lock (_sync)
        {
            ThrowIfDisposedLocked();

            if (_reconnectTask is { IsCompleted: false } activeReconnect)
                return ct.CanBeCanceled ? activeReconnect.WaitAsync(ct) : activeReconnect;

            if (_stopping || !_reconnectEnabled)
                return Task.FromResult(false);

            var lifetimeToken = EnsureLifetimeLocked();
            var reconnectCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken, ct);

            _isReconnecting = true;
            _reconnectAttempts = 0;
            if (_lifecycleState == ProviderConnectionLifecycleState.Connected)
                _lastDisconnectedAt = DateTimeOffset.UtcNow;
            _lifecycleState = ProviderConnectionLifecycleState.Reconnecting;
            snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);

            reconnectTask = RunReconnectAsync(reconnectTransaction, reconnectCts, ct, cleanupRejectedInitialization);
            _reconnectTask = reconnectTask;
        }

        Publish(snapshot);
        return reconnectTask;
    }

    /// <summary>
    /// Cancels the connection lifetime, waits for the tracked reconnect operation, and
    /// then invokes transport-specific cleanup exactly once for this disconnect call.
    /// </summary>
    public Task DisconnectAsync(
        Func<CancellationToken, Task> disconnectTransaction,
        CancellationToken ct = default)
        => DisconnectAsync(disconnectTransaction, abortPendingTransport: null, ct);

    internal async Task DisconnectAsync(
        Func<CancellationToken, Task> disconnectTransaction,
        Action? abortPendingTransport,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(disconnectTransaction);

        await _disconnectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Task<bool>? reconnectTask;
            CancellationTokenSource? lifetimeCts;
            ProviderConnectionSupervisorSnapshot snapshot;

            lock (_sync)
            {
                ThrowIfDisposedLocked();

                _stopping = true;
                _reconnectEnabled = false;
                _connectFailureIsRetryable = false;
                _lifecycleState = ProviderConnectionLifecycleState.Disconnecting;
                reconnectTask = _reconnectTask;
                lifetimeCts = _lifetimeCts;
                snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
            }

            Publish(snapshot);

            try
            {
                lifetimeCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // A concurrent completed operation may already have released the source.
            }

            try
            {
                if (reconnectTask != null)
                {
                    try
                    {
                        await reconnectTask.WaitAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Expected when disconnect cancels the connection lifetime.
                    }
                }

                await _operationGate.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && abortPendingTransport != null)
            {
                // Only the owner of the disconnect gate may detach this transport. Its
                // cancelled initializer still owns the operation gate until it unwinds.
                try
                {
                    abortPendingTransport();
                }
                finally
                {
                    CompleteDisconnect(lifetimeCts);
                }
                throw;
            }

            try
            {
                var disconnectTask = disconnectTransaction(ct);
                try
                {
                    await disconnectTask.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested && !disconnectTask.IsCompleted)
                {
                    ObserveDeferredDisconnect(disconnectTask);
                    throw;
                }
            }
            finally
            {
                try
                {
                    CompleteDisconnect(lifetimeCts);
                }
                finally
                {
                    _operationGate.Release();
                }
            }
        }
        finally
        {
            _disconnectGate.Release();
        }
    }

    private void CompleteDisconnect(CancellationTokenSource? lifetimeCts)
    {
        ProviderConnectionSupervisorSnapshot snapshot;
        lock (_sync)
        {
            _lastDisconnectedAt = DateTimeOffset.UtcNow;
            _isReconnecting = false;
            // An interrupted reconnect clears its own task and releases any joiners on exit.
            if (_reconnectTask is { IsCompleted: true })
                _reconnectTask = null;
            _lifetimeCts = null;
            _stopping = false;
            _lastError = null;
            _lastFailureKind = null;
            _lifecycleState = ProviderConnectionLifecycleState.Disconnected;
            snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
        }

        lifetimeCts?.Dispose();
        Publish(snapshot);
    }

    /// <summary>
    /// Marks a previously complete connection as degraded. Returns true only for the
    /// first active loss notification, allowing callers to suppress duplicate reconnects.
    /// </summary>
    public bool MarkConnectionLost(Exception? error = null)
        => MarkConnectionLost(error, expectedAttemptId: null);

    internal bool MarkConnectionLost(Exception? error, long? expectedAttemptId)
    {
        ProviderConnectionSupervisorSnapshot snapshot;

        lock (_sync)
        {
            if (_disposed || _stopping || !_reconnectEnabled ||
                (expectedAttemptId.HasValue && expectedAttemptId.Value != _connectionAttemptId) ||
                _lifecycleState != ProviderConnectionLifecycleState.Connected)
            {
                return false;
            }

            _lastDisconnectedAt = DateTimeOffset.UtcNow;
            if (error != null)
            {
                _lastError = error.Message;
                _lastFailureKind = ProviderFailureClassifier.Classify(error);
            }

            _lifecycleState = ProviderConnectionLifecycleState.Degraded;
            snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
        }

        Publish(snapshot);
        return true;
    }

    internal long ConnectionAttemptId
    {
        get
        {
            lock (_sync)
                return _connectionAttemptId;
        }
    }

    internal bool TryRecordInitializationFailure(Exception error, long expectedAttemptId)
    {
        ArgumentNullException.ThrowIfNull(error);
        lock (_sync)
        {
            if (_disposed || _stopping || !_initializationActive ||
                expectedAttemptId != _connectionAttemptId ||
                (_lifecycleState is not (ProviderConnectionLifecycleState.Connecting or ProviderConnectionLifecycleState.Reconnecting) &&
                 !(_isReconnecting && _lifecycleState == ProviderConnectionLifecycleState.Failed)))
                return false;

            _initializationFailure ??= error;
            return true;
        }
    }

    /// <summary>
    /// Records a provider failure without changing a healthy lifecycle state.
    /// </summary>
    public void RecordFailure(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);

        ProviderConnectionSupervisorSnapshot snapshot;
        lock (_sync)
        {
            if (IsStoppedLocked)
                return;

            _lastError = error.Message;
            _lastFailureKind = ProviderFailureClassifier.Classify(error);
            snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
        }

        Publish(snapshot);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        lock (_disposeSync)
            return new ValueTask(_disposeTask ??= DisposeWithTimeoutAsync());
    }

    internal ValueTask DisposeAsync(CancellationToken ct)
    {
        lock (_disposeSync)
            return new ValueTask(_disposeTask ??= DisposeCoreAsync(ct));
    }

    private async Task DisposeWithTimeoutAsync()
    {
        using var shutdownCts = new CancellationTokenSource(DefaultDisposeTimeout);
        await DisposeCoreAsync(shutdownCts.Token).ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync(CancellationToken ct)
    {
        lock (_sync)
        {
            if (_disposed)
                return;
        }

        try
        {
            await DisconnectAsync(static _ => Task.CompletedTask, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _log.Warning(
                "Timed out waiting for {Provider} connection operations during supervisor disposal; forcing terminal state",
                _providerName);
        }
        finally
        {
            CancellationTokenSource? lifetimeCts;
            ProviderConnectionSupervisorSnapshot snapshot;
            lock (_sync)
            {
                lifetimeCts = _lifetimeCts;
                _disposed = true;
                _stopping = true;
                _reconnectEnabled = false;
                _isReconnecting = false;
                _lifecycleState = ProviderConnectionLifecycleState.Disconnected;
                _lastDisconnectedAt ??= DateTimeOffset.UtcNow;
                snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
            }

            try
            {
                lifetimeCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            Publish(snapshot);
        }

        GC.SuppressFinalize(this);
    }

    internal CancellationToken ConnectionLifetimeToken
    {
        get
        {
            lock (_sync)
            {
                ThrowIfDisposedLocked();
                return _lifetimeCts?.Token
                    ?? throw new InvalidOperationException($"{_providerName} connection lifetime is not active.");
            }
        }
    }

    // A cancelled initializer may finish after forced shutdown published Disconnected.
    private bool IsStoppedLocked => _disposed || _stopping || _lifecycleState == ProviderConnectionLifecycleState.Disconnected;

    private void RecordConnectCancellation(OperationCanceledException error)
    {
        ProviderConnectionSupervisorSnapshot snapshot;
        lock (_sync)
        {
            if (IsStoppedLocked)
                return;
            _reconnectEnabled = false;
            _lastError = error.Message;
            _lastFailureKind = ProviderFailureKind.Cancelled;
            _lifecycleState = ProviderConnectionLifecycleState.Disconnected;
            snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
        }

        Publish(snapshot);
    }

    private void RecordReconnectCancellation(OperationCanceledException error)
    {
        ProviderConnectionSupervisorSnapshot snapshot;
        lock (_sync)
        {
            if (IsStoppedLocked)
                return;
            _lastError = error.Message;
            _lastFailureKind = ProviderFailureKind.Cancelled;
            _lifecycleState = ProviderConnectionLifecycleState.Degraded;
            snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
        }

        Publish(snapshot);
    }

    private void RecordTerminalFailure(Exception error)
    {
        CancellationTokenSource? lifetimeCts;
        ProviderConnectionSupervisorSnapshot snapshot;

        lock (_sync)
        {
            if (IsStoppedLocked)
                return;
            _reconnectEnabled = false;
            _lastError = error.Message;
            _lastFailureKind = ProviderFailureClassifier.Classify(error);
            _lifecycleState = ProviderConnectionLifecycleState.Failed;
            _connectFailureIsRetryable = ProviderFailureClassifier.IsRetryable(_lastFailureKind.Value);

            lifetimeCts = _lifetimeCts;
            snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
        }

        try
        {
            lifetimeCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        Publish(snapshot);
    }

    private void MarkReconnectFailed()
    {
        ProviderConnectionSupervisorSnapshot snapshot;
        lock (_sync)
        {
            if (IsStoppedLocked)
                return;
            _reconnectEnabled = false;
            _lifecycleState = ProviderConnectionLifecycleState.Failed;
            snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
        }

        Publish(snapshot);
    }

    private void ObserveDeferredDisconnect(Task disconnectTask)
        => _ = ObserveDeferredDisconnectAsync(disconnectTask);

    private async Task ObserveDeferredDisconnectAsync(Task disconnectTask)
    {
        try
        {
            await disconnectTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A cooperative transaction may finish cancellation after the caller's bounded wait.
        }
        catch (Exception ex)
        {
            _log.Warning(
                ex,
                "Deferred {Provider} disconnect transaction failed after the caller stopped waiting",
                _providerName);
        }
    }

    private CancellationToken EnsureLifetimeLocked()
    {
        if (_lifetimeCts is { IsCancellationRequested: false })
            return _lifetimeCts.Token;

        _lifetimeCts?.Dispose();
        _lifetimeCts = new CancellationTokenSource();
        return _lifetimeCts.Token;
    }

    private void BeginInitializationLocked()
    {
        _connectionAttemptId++;
        _initializationFailure = null;
        _initializationActive = true;
    }

    private void ThrowIfInitializationFailedLocked()
    {
        if (_initializationFailure != null)
            ExceptionDispatchInfo.Capture(_initializationFailure).Throw();
    }

    private Exception? EndInitialization()
    {
        lock (_sync)
        {
            _initializationActive = false;
            return _initializationFailure;
        }
    }

    private async Task CleanupRejectedInitializationAsync(Func<Task>? cleanup)
    {
        if (cleanup == null)
            return;
        try
        {
            await cleanup().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Cleanup after rejected {Provider} initialization failed", _providerName);
        }
    }

    private TimeSpan CalculateReconnectDelay(int attempt)
        => Backoff.ExponentialDelay(attempt, _retryBaseDelay, _maxRetryDelay, jitterFraction: 0.2);

    private ProviderConnectionSupervisorSnapshot CreateSnapshotLocked(DateTimeOffset now)
        => new(
            LifecycleState: _lifecycleState,
            IsConnected: _lifecycleState == ProviderConnectionLifecycleState.Connected,
            IsReconnecting: _isReconnecting,
            ReconnectAttempts: _reconnectAttempts,
            LastConnectedAt: _lastConnectedAt,
            LastDisconnectedAt: _lastDisconnectedAt,
            LastReconnectAttemptAt: _lastReconnectAttemptAt,
            LastError: _lastError,
            LastFailureKind: _lastFailureKind,
            ConnectionAge: _lifecycleState == ProviderConnectionLifecycleState.Connected && _lastConnectedAt.HasValue
                ? now - _lastConnectedAt.Value
                : null);

    private void Publish(ProviderConnectionSupervisorSnapshot snapshot)
    {
        _log.Debug(
            "{Provider} connection supervisor state {LifecycleState}, reconnecting: {IsReconnecting}, attempt: {Attempt}",
            _providerName,
            snapshot.LifecycleState,
            snapshot.IsReconnecting,
            snapshot.ReconnectAttempts);

        try
        {
            StateChanged?.Invoke(snapshot);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "{Provider} connection supervisor state handler failed", _providerName);
        }
    }

    private void ThrowIfDisposedLocked()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(ProviderConnectionSupervisor));
    }
}

/// <summary>
/// Immutable, transport-neutral provider connection lifecycle diagnostics.
/// </summary>
public sealed record ProviderConnectionSupervisorSnapshot(
    ProviderConnectionLifecycleState LifecycleState,
    bool IsConnected,
    bool IsReconnecting,
    int ReconnectAttempts,
    DateTimeOffset? LastConnectedAt,
    DateTimeOffset? LastDisconnectedAt,
    DateTimeOffset? LastReconnectAttemptAt,
    string? LastError,
    ProviderFailureKind? LastFailureKind,
    TimeSpan? ConnectionAge);
