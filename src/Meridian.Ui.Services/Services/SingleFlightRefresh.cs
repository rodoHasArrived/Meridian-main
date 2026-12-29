using System;
using System.Threading;
using System.Threading.Tasks;

namespace Meridian.Ui.Services.Services;

/// <summary>How a <see cref="SingleFlightRefresh"/> attempt ended.</summary>
public enum RefreshOutcome
{
    /// <summary>The refresh ran to its end.</summary>
    Completed,

    /// <summary>Nothing ran, because the previous refresh is still in flight.</summary>
    Skipped,

    /// <summary>The refresh was superseded or stopped; its result must not be used.</summary>
    Cancelled,

    /// <summary>The refresh was still current when it exceeded its time limit.</summary>
    TimedOut
}

/// <summary>
/// Runs timer-driven refreshes one at a time. A tick that arrives while a refresh is in flight is
/// skipped rather than cancelling it, so a server slower than the tick interval still delivers.
/// </summary>
/// <remarks>
/// The refresh must check its token after each await and before it applies a result. When
/// <see cref="Cancel"/> and the refresh share one synchronization context, as on a UI thread, that
/// check guarantees that a superseded result is never applied.
/// </remarks>
public sealed class SingleFlightRefresh
{
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private CancellationTokenSource? _current;

    /// <param name="timeout">Time limit of one refresh, so a hung request cannot block later ticks.</param>
    /// <param name="timeProvider">Clock that measures the limit; the system clock by default.</param>
    public SingleFlightRefresh(TimeSpan timeout, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        _timeout = timeout;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Runs <paramref name="refreshAsync"/> unless one is already in flight. Cancellation and
    /// timeout are reported as outcomes; other exceptions propagate.
    /// </summary>
    public async Task<RefreshOutcome> TryRunAsync(
        Func<CancellationToken, Task> refreshAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(refreshAsync);

        using var timeout = new CancellationTokenSource(_timeout, _timeProvider);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        lock (_gate)
        {
            if (_current is not null)
                return RefreshOutcome.Skipped;
            _current = attempt;
        }

        try
        {
            // Resume on the caller's context: view models apply results on the UI thread.
            await refreshAsync(attempt.Token);
            return IsCurrent(attempt) && !cancellationToken.IsCancellationRequested
                ? RefreshOutcome.Completed
                : RefreshOutcome.Cancelled;
        }
        catch (OperationCanceledException)
        {
            return timeout.IsCancellationRequested && IsCurrent(attempt) && !cancellationToken.IsCancellationRequested
                ? RefreshOutcome.TimedOut
                : RefreshOutcome.Cancelled;
        }
        finally
        {
            lock (_gate)
            {
                if (_current == attempt)
                    _current = null;
            }
        }
    }

    /// <summary>
    /// Cancels the refresh in flight, if any, and lets the next one start at once. Call it when the
    /// subject of the refresh changes or the view stops.
    /// </summary>
    public void Cancel()
    {
        CancellationTokenSource? attempt;
        lock (_gate)
        {
            attempt = _current;
            _current = null;
        }

        try
        {
            attempt?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It finished between the two steps.
        }
    }

    private bool IsCurrent(CancellationTokenSource attempt)
    {
        lock (_gate)
            return _current == attempt;
    }
}
