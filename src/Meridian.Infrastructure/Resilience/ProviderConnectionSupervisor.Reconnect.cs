using System.Numerics;
using System.Runtime.ExceptionServices;

namespace Meridian.Infrastructure.Resilience;

public sealed partial class ProviderConnectionSupervisor
{
    // The first attempts are all logged; later ones at 16, 32 and then every 64th, so a long outage
    // stays visible in the log (every hour or two) without flooding it.
    private const int AlwaysLoggedAttempts = 10;
    private const int LongOutageLogInterval = 64;

    private TaskCompletionSource<ReconnectAttemptOutcome>? _attemptWaiter;
    private TaskCompletionSource? _retryNow;

    // The running attempt, and whether an explicit connect asked for a new one in its place.
    private CancellationTokenSource? _attemptCts;
    private bool _restartAttempt;

    // Set when an explicit connect failed in a way that trying again can fix, until the next connect
    // or disconnect.
    private bool _connectFailureIsRetryable;

    /// <summary>How one reconnect attempt ended, or that the cycle ended without another attempt.</summary>
    private readonly record struct ReconnectAttemptOutcome(bool AttemptCompleted, Exception? Failure);

    /// <summary>
    /// False while a long reconnect cycle runs an attempt whose failure should only be logged at debug.
    /// </summary>
    internal bool ShouldLogConnectionFailure
    {
        get
        {
            lock (_sync)
                return !_isReconnecting || ShouldLogAttempt(_reconnectAttempts);
        }
    }

    internal static bool ShouldLogAttempt(int attempt)
        => attempt <= AlwaysLoggedAttempts
            || (attempt < LongOutageLogInterval && BitOperations.IsPow2(attempt))
            || attempt % LongOutageLogInterval == 0;

    private async Task<bool> RunReconnectAsync(
        Func<CancellationToken, Task> reconnectTransaction,
        CancellationTokenSource reconnectCts,
        CancellationToken callerToken,
        Func<Task>? cleanupRejectedInitialization)
    {
        // Ensure the task is assigned under the supervisor lock before work can complete.
        await Task.Yield();

        var operationLockTaken = false;
        var succeeded = false;
        try
        {
            await _operationGate.WaitAsync(reconnectCts.Token).ConfigureAwait(false);
            operationLockTaken = true;

            var unlimited = _maxReconnectAttempts == UnlimitedReconnectAttempts;
            for (var attempt = 1; unlimited || attempt <= _maxReconnectAttempts; attempt++)
            {
                reconnectCts.Token.ThrowIfCancellationRequested();

                ProviderConnectionSupervisorSnapshot snapshot;
                lock (_sync)
                {
                    _reconnectAttempts = attempt;
                    _lastReconnectAttemptAt = DateTimeOffset.UtcNow;
                    snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
                }

                Publish(snapshot);

                var logAttempt = ShouldLogAttempt(attempt);
                var delay = CalculateReconnectDelay(attempt);
                if (logAttempt)
                {
                    _log.Information(
                        "{Provider} reconnection attempt {Attempt} (limit {Limit}) in {Delay}ms",
                        _providerName,
                        attempt,
                        DescribeAttemptLimit(),
                        delay.TotalMilliseconds);
                }

                await WaitForNextAttemptAsync(delay, reconnectCts.Token).ConfigureAwait(false);

                // An attempt can itself retry for a minute or more, so an explicit connect has to be
                // able to end it without ending the cycle.
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(reconnectCts.Token);
                lock (_sync)
                {
                    BeginInitializationLocked();
                    _attemptCts = attemptCts;
                    _restartAttempt = false;
                }

                var transactionCompleted = false;
                TaskCompletionSource<ReconnectAttemptOutcome>? waiter = null;
                try
                {
                    await reconnectTransaction(attemptCts.Token).ConfigureAwait(false);
                    transactionCompleted = true;

                    lock (_sync)
                    {
                        reconnectCts.Token.ThrowIfCancellationRequested();
                        if (_stopping)
                            return false;

                        ThrowIfInitializationFailedLocked();
                        _initializationActive = false;

                        _lastConnectedAt = DateTimeOffset.UtcNow;
                        _lastError = null;
                        _lastFailureKind = null;
                        _reconnectEnabled = true;
                        _lifecycleState = ProviderConnectionLifecycleState.Connected;
                        waiter = EndAttemptLocked();

                        // The handlers below take time, and the connection can be lost again before they
                        // return. That loss has to start a new cycle, not join this one, which is over.
                        _isReconnecting = false;
                        _reconnectTask = null;
                        succeeded = true;
                        snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
                    }

                    Publish(snapshot);
                    _log.Information(
                        "{Provider} complete connection transaction succeeded after {Attempts} reconnect attempts",
                        _providerName,
                        attempt);
                    waiter?.TrySetResult(new ReconnectAttemptOutcome(AttemptCompleted: true, Failure: null));
                    return true;
                }
                catch (OperationCanceledException) when (reconnectCts.IsCancellationRequested)
                {
                    var initializationFailure = EndInitialization();
                    if (transactionCompleted && (initializationFailure != null || callerToken.IsCancellationRequested))
                        await CleanupRejectedInitializationAsync(cleanupRejectedInitialization).ConfigureAwait(false);
                    throw;
                }
                catch (Exception ex)
                {
                    var initializationFailure = EndInitialization();
                    if (initializationFailure != null && transactionCompleted)
                        await CleanupRejectedInitializationAsync(cleanupRejectedInitialization).ConfigureAwait(false);
                    reconnectCts.Token.ThrowIfCancellationRequested();
                    var failure = initializationFailure ?? ex;
                    // Nobody cancelled this cycle, so a cancellation here is a timeout inside the
                    // transaction (for example an HTTP token request) and must not end the reconnect.
                    var failureKind = failure is OperationCanceledException
                        ? ProviderFailureKind.TransientNetworkFailure
                        : ProviderFailureClassifier.Classify(failure);
                    var retryable = ProviderFailureClassifier.IsRetryable(failureKind);

                    bool restart;
                    lock (_sync)
                    {
                        if (IsStoppedLocked)
                            return false;
                        restart = _restartAttempt && retryable;
                        _attemptCts = null;
                        // The caller that asked for a restart waits for the attempt that follows.
                        if (!restart)
                        {
                            waiter = EndAttemptLocked();
                            _lastError = failure.Message;
                            _lastFailureKind = failureKind;
                        }

                        snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
                    }

                    if (restart)
                    {
                        // It was stopped rather than failed, so it does not count towards the limits.
                        _log.Debug("{Provider} reconnect attempt {Attempt} restarted by an explicit connect", _providerName, attempt);
                        attempt--;
                        continue;
                    }

                    Publish(snapshot);

                    if (!retryable)
                    {
                        _log.Error(
                            failure,
                            "{Provider} reconnection stopped after non-retryable {FailureKind} failure on attempt {Attempt}",
                            _providerName,
                            failureKind,
                            attempt);
                        MarkReconnectFailed();
                        waiter?.TrySetResult(new ReconnectAttemptOutcome(AttemptCompleted: true, failure));
                        return false;
                    }

                    if (logAttempt)
                    {
                        _log.Warning(
                            failure,
                            "{Provider} complete reconnection transaction {Attempt} (limit {Limit}) failed with {FailureKind}",
                            _providerName,
                            attempt,
                            DescribeAttemptLimit(),
                            failureKind);
                    }

                    if (unlimited && attempt == _attemptsBeforeFailed)
                    {
                        MarkFailedWhileRetrying();
                        _log.Error(
                            "{Provider} is still down after {Attempts} reconnect attempts; marked failed and retrying about every {MaxDelaySeconds}s, logged less often from here",
                            _providerName,
                            attempt,
                            _maxRetryDelay.TotalSeconds);
                    }

                    waiter?.TrySetResult(new ReconnectAttemptOutcome(AttemptCompleted: true, failure));
                }
            }

            _log.Error(
                "{Provider} failed to complete a connection transaction after {Attempts} reconnect attempts",
                _providerName,
                _maxReconnectAttempts);
            MarkReconnectFailed();
            return false;
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            // The connection lifetime was cancelled by explicit disconnect.
            return false;
        }
        catch (OperationCanceledException ex)
        {
            RecordReconnectCancellation(ex);
            throw;
        }
        finally
        {
            // After a success the reconnect fields can already belong to the next cycle, which waits for
            // the gate; publishing before the release keeps its states behind this one.
            if (succeeded)
                Publish(GetSnapshot());

            if (operationLockTaken)
                _operationGate.Release();

            reconnectCts.Dispose();

            if (!succeeded)
                EndUnsuccessfulReconnect();
        }
    }

    private void EndUnsuccessfulReconnect()
    {
        ProviderConnectionSupervisorSnapshot snapshot;
        TaskCompletionSource<ReconnectAttemptOutcome>? unserved;
        lock (_sync)
        {
            _isReconnecting = false;
            _reconnectTask = null;
            unserved = EndAttemptLocked();
            snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
        }

        unserved?.TrySetResult(default);
        Publish(snapshot);
    }

    /// <summary>
    /// Allows <c>ReconnectAsync</c> after a first connection that never succeeded. Without this only
    /// a connection that was up before is retried. Returns false when there was no such failure, when a
    /// retry cannot fix it, or when reconnecting is turned off.
    /// </summary>
    internal bool AllowReconnectAfterFailedConnect()
    {
        lock (_sync)
        {
            if (_disposed || _stopping || !_connectFailureIsRetryable || _maxReconnectAttempts == 0)
                return false;

            _connectFailureIsRetryable = false;
            _reconnectEnabled = true;
            return true;
        }
    }

    private string DescribeAttemptLimit()
        => _maxReconnectAttempts == UnlimitedReconnectAttempts
            ? "none"
            : _maxReconnectAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Waits for the retry delay. An explicit connect ends the wait early, and so does cancellation.
    /// </summary>
    private async Task WaitForNextAttemptAsync(TimeSpan delay, CancellationToken ct)
    {
        TaskCompletionSource retryNow;
        lock (_sync)
        {
            if (_attemptWaiter is not null)
                return;
            retryNow = _retryNow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var delayTask = _delayAsync(delay, delayCts.Token);
            if (await Task.WhenAny(delayTask, retryNow.Task).ConfigureAwait(false) == delayTask)
                await delayTask.ConfigureAwait(false);
            else
                await delayCts.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
                _retryNow = null;
        }

        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// When a reconnect is running, starts a new attempt now, in place of the retry delay or of the
    /// attempt in progress, and waits for its result. Callers that arrive meanwhile share it. Returns
    /// true when the connection is established, throws the attempt's failure, and returns false when
    /// there is no reconnect to join (or it ended), so the caller runs its own connection transaction.
    /// </summary>
    private async Task<bool> TryJoinReconnectAttemptAsync(CancellationToken ct)
    {
        Task<ReconnectAttemptOutcome> attempt;
        TaskCompletionSource? retryNow;
        CancellationTokenSource? interrupted = null;
        lock (_sync)
        {
            ThrowIfDisposedLocked();
            if (_stopping ||
                _lifecycleState == ProviderConnectionLifecycleState.Connected ||
                _reconnectTask is not { IsCompleted: false })
            {
                return false;
            }

            if (_attemptWaiter is null)
            {
                _attemptWaiter = new TaskCompletionSource<ReconnectAttemptOutcome>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                interrupted = _attemptCts;
                _restartAttempt = interrupted is not null;
            }

            attempt = _attemptWaiter.Task;
            retryNow = _retryNow;
        }

        retryNow?.TrySetResult();
        try
        {
            interrupted?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The attempt ended by itself in the meantime.
        }

        var outcome = await attempt.WaitAsync(ct).ConfigureAwait(false);
        if (outcome.Failure is not null)
            ExceptionDispatchInfo.Capture(outcome.Failure).Throw();
        return outcome.AttemptCompleted;
    }

    // Takes the callers this attempt answers; one that arrives later is answered by the next attempt.
    private TaskCompletionSource<ReconnectAttemptOutcome>? EndAttemptLocked()
    {
        var waiter = _attemptWaiter;
        _attemptWaiter = null;
        _attemptCts = null;
        return waiter;
    }

    /// <summary>
    /// Reports the connection as failed without ending the reconnect cycle: failover and health
    /// surfaces react, <c>IsReconnecting</c> stays true, and a later attempt can still succeed.
    /// </summary>
    private void MarkFailedWhileRetrying()
    {
        ProviderConnectionSupervisorSnapshot snapshot;
        lock (_sync)
        {
            if (IsStoppedLocked)
                return;
            _lifecycleState = ProviderConnectionLifecycleState.Failed;
            snapshot = CreateSnapshotLocked(DateTimeOffset.UtcNow);
        }

        Publish(snapshot);
    }
}
