using Meridian.Strategies.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Applies the decision-trace retention policy (<see cref="StrategyDecisionTraceRetentionOptions"/>)
/// once at startup and then on its sweep interval. With no retention configured, the default, it
/// exits at once and removes nothing. A sweep that fails is logged and the next one retries.
/// </summary>
public sealed class StrategyDecisionTraceRetentionHostedService : BackgroundService
{
    private readonly StrategyDecisionTraceRetention _retention;
    private readonly ILogger<StrategyDecisionTraceRetentionHostedService> _logger;
    private readonly TimeProvider _clock;

    public StrategyDecisionTraceRetentionHostedService(
        StrategyDecisionTraceRetention retention,
        ILogger<StrategyDecisionTraceRetentionHostedService> logger,
        TimeProvider? clock = null)
    {
        _retention = retention ?? throw new ArgumentNullException(nameof(retention));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Runs one sweep. Returns false when no retention is configured, so nothing was swept.</summary>
    public async Task<bool> SweepOnceAsync(CancellationToken ct)
    {
        if (_retention.Options.KeepsAll)
            return false;
        try
        {
            var result = await _retention.SweepAsync(ct).ConfigureAwait(false);
            if (!result.Applied)
                _logger.LogWarning("Decision trace retention is configured but was not applied: {Reason}", result.Note);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Decision trace retention sweep failed; the next sweep will retry");
        }

        return true;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Leave host startup before reading the trace directory.
        await Task.Yield();
        try
        {
            if (!await SweepOnceAsync(stoppingToken).ConfigureAwait(false))
                return;

            using var timer = new PeriodicTimer(TimeSpan.FromHours(_retention.Options.SweepIntervalHours), _clock);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await SweepOnceAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }
}
