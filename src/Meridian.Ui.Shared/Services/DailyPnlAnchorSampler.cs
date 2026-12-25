using Meridian.Risk.Rules;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Measures the trading day's P&amp;L on a fixed cadence while a daily loss limit is configured, so
/// the day's anchor is taken as the day begins rather than at the first order of the day. Without
/// it, a loss the book took before its first order (an overnight gap the opening marks reveal, or an
/// open position falling through the morning) would be inside the anchor and never count.
/// <para>
/// Measuring is the only side effect: the source anchors a new day at its first measurement and
/// otherwise only reads. With the limit unset the sampler exits at once and measures nothing. A
/// measurement the source cannot make (no marks yet, recovery still running) takes no anchor, and
/// the next tick tries again.
/// </para>
/// </summary>
public sealed class DailyPnlAnchorSampler : BackgroundService
{
    /// <summary>How often the day is measured while a limit is set.</summary>
    public static readonly TimeSpan SampleInterval = TimeSpan.FromMinutes(1);

    private readonly IDailyPnlSource _source;
    private readonly DailyLossLimitOptions _options;
    private readonly ILogger<DailyPnlAnchorSampler> _logger;
    private readonly TimeProvider _clock;

    public DailyPnlAnchorSampler(
        IDailyPnlSource source,
        DailyLossLimitOptions options,
        ILogger<DailyPnlAnchorSampler> logger,
        TimeProvider? clock = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Takes one measurement. Returns false when the limit is unset, so nothing was measured.
    /// A source that throws is logged and does not stop later samples.
    /// </summary>
    public bool SampleOnce()
    {
        if (_options.MaxDailyLoss is null)
            return false;
        try
        {
            var measurement = _source.Measure();
            if (measurement.DailyPnl is null)
            {
                _logger.LogDebug(
                    "Daily P&L for {TradingDate} could not be sampled: {Reason}",
                    measurement.TradingDate,
                    measurement.UnmeasurableReason);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "Daily P&L sample failed; the next sample will retry");
        }

        return true;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Leave host startup before the first read of the book.
        await Task.Yield();
        if (!SampleOnce())
            return;

        using var timer = new PeriodicTimer(SampleInterval, _clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                SampleOnce();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }
}
