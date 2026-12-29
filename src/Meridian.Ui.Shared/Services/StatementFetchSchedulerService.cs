using Meridian.FinancialOperations.Reconciliation.Connectors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Minimal scheduled-fetch loop for statement connectors: every minute, runs any enabled
/// fetch schedule that is due (fetch → commit → reconciliation queue). Failures are
/// recorded on the schedule and never crash the loop, and downstream duplicate-key
/// idempotency makes repeated or overlapping runs safe.
/// </summary>
public sealed class StatementFetchSchedulerService(
    IServiceProvider serviceProvider,
    ILogger<StatementFetchSchedulerService> logger) : BackgroundService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var runner = serviceProvider.GetService<StatementFetchScheduleRunner>();
        var threeWay = serviceProvider.GetService<ThreeWayReconciliationScheduleRunner>();
        var pickups = serviceProvider.GetService<StatementPickup[]>() ?? [];
        if (runner is null && threeWay is null && pickups.Length == 0)
        {
            logger.LogDebug("Statement fetch scheduler idle: connector services are not registered in this host.");
            return;
        }

        using var timer = new PeriodicTimer(TickInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var ran = runner is null ? 0 : await runner.RunDueSchedulesAsync(DateTimeOffset.UtcNow, stoppingToken).ConfigureAwait(false);
                if (ran > 0)
                {
                    logger.LogInformation("Statement fetch scheduler executed {Count} due schedule(s).", ran);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Statement fetch scheduler tick failed; retrying on the next interval.");
            }

            try
            {
                if (threeWay is not null)
                    await threeWay.RunDueAsync(DateTimeOffset.UtcNow, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Three-way scheduler tick failed ({FailureType}); retrying on the next interval.", ex.GetType().Name);
            }

            try
            {
                if (pickups.Length > 0)
                    await serviceProvider.GetRequiredService<BankFeedTransportService>().RunPickupsAsync(
                        serviceProvider.GetRequiredService<StatementInbox>(), pickups, DateTimeOffset.UtcNow, logger, stoppingToken)
                        .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Statement pickup unavailable ({FailureType}).", ex.GetType().Name);
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}

/// <summary>
/// Registers the statement fetch scheduler as a shared singleton and hosted service.
/// </summary>
public static class StatementFetchSchedulerServiceCollectionExtensions
{
    public static IServiceCollection AddStatementFetchSchedulerHostedService(this IServiceCollection services)
    {
        services.TryAddSingleton<StatementFetchSchedulerService>();
        services.AddHostedService(sp => sp.GetRequiredService<StatementFetchSchedulerService>());
        return services;
    }
}
