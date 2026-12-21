using System;
using System.Threading;
using System.Threading.Tasks;
using Meridian.Ui.Services.Contracts;

namespace Meridian.Ui.Services.Services;

/// <summary>
/// Coordinates manual and recurring data-quality refresh work independently of any UI framework.
/// </summary>
public sealed class DataQualityRefreshCoordinator : IDisposable
{
    private readonly IRefreshScheduler _scheduler;
    private readonly Func<CancellationToken, Task> _refreshAsync;
    private readonly Action<Exception>? _onRefreshError;
    private readonly object _lifetimeGate = new();
    private object? _pendingStart;
    private volatile bool _isStarted;

    public DataQualityRefreshCoordinator(
        IRefreshScheduler scheduler,
        Func<CancellationToken, Task> refreshAsync,
        Action<Exception>? onRefreshError = null)
    {
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _refreshAsync = refreshAsync ?? throw new ArgumentNullException(nameof(refreshAsync));
        _onRefreshError = onRefreshError;
    }

    public bool IsStarted => _isStarted;

    public async Task StartAsync(TimeSpan interval, CancellationToken cancellationToken = default)
    {
        var attempt = new object();
        lock (_lifetimeGate)
        {
            if (_isStarted || _pendingStart is not null || cancellationToken.IsCancellationRequested)
                return;
            _pendingStart = attempt;
        }

        try
        {
            await RefreshCoreAsync(cancellationToken).ConfigureAwait(false);
            lock (_lifetimeGate)
            {
                // The page may have closed and reopened for another operator while
                // its first read was in flight. Only the original activation can arm it.
                if (_pendingStart != attempt || cancellationToken.IsCancellationRequested)
                    return;
                _scheduler.Start(interval, RefreshCoreAsync, cancellationToken);
                _isStarted = true;
            }
        }
        finally
        {
            lock (_lifetimeGate)
            {
                if (_pendingStart == attempt)
                    _pendingStart = null;
            }
        }
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default)
        => RefreshCoreAsync(cancellationToken);

    public void Stop()
    {
        lock (_lifetimeGate)
        {
            _pendingStart = null;
            if (!_isStarted)
                return;
            _isStarted = false;
            _scheduler.Stop();
        }
    }

    public void Dispose()
    {
        Stop();
        _scheduler.Dispose();
    }

    private async Task RefreshCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _refreshAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal cancellation path.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _onRefreshError?.Invoke(ex);
        }
    }
}
