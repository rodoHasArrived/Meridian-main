using System.Threading;
using System.Threading.Tasks;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;

namespace Meridian.Wpf.Services;

/// <summary>
/// WPF singleton wrapper around <see cref="BacktestEngine"/> that manages the active backtest
/// run state and exposes the last result to the UI.
/// </summary>
public sealed class BacktestService
{
    private readonly Func<BacktestRequest, BacktestEngine> _engineFactory;
    private CancellationTokenSource? _cts;

    public BacktestResult? LastResult { get; private set; }
    public bool IsRunning { get; private set; }

    public event EventHandler<BacktestResult>? BacktestCompleted;
    public event EventHandler? BacktestCancelled;

    public BacktestService(Func<BacktestRequest, BacktestEngine> engineFactory)
    {
        _engineFactory = engineFactory ?? throw new ArgumentNullException(nameof(engineFactory));
    }

    /// <summary>Starts a backtest run asynchronously. Only one run may be active at a time.</summary>
    public async Task<BacktestResult?> RunAsync(
        BacktestRequest request,
        IBacktestStrategy strategy,
        IProgress<BacktestProgressEvent>? progress = null, CancellationToken ct = default)
    {
        if (IsRunning)
            return null;

        using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _cts = runCancellation;
        IsRunning = true;

        try
        {
            runCancellation.Token.ThrowIfCancellationRequested();
            var result = await _engineFactory(request).RunAsync(request, strategy, progress, runCancellation.Token);
            LastResult = result;
            BacktestCompleted?.Invoke(this, result);
            return result;
        }
        catch (OperationCanceledException)
        {
            BacktestCancelled?.Invoke(this, EventArgs.Empty);
            return null;
        }
        finally
        {
            _cts = null;
            IsRunning = false;
        }
    }

    /// <summary>Cancels the active backtest run if one is in progress.</summary>
    public void Cancel() => _cts?.Cancel();
}
