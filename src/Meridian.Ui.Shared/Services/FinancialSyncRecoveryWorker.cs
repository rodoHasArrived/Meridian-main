using Meridian.Application.Integrations;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.FundAccounts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <summary>Only retained host bindings can supply authority to scheduled work. The durable queue survives shutdown.</summary>
internal sealed class FinancialSyncRecoveryWorker(IServiceProvider services, ILogger<FinancialSyncRecoveryWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var store = services.GetService<IFinancialSyncStore>();
        if (store is null)
            return;
        var scopes = services.GetRequiredService<PlaidSyncScopeResolver>();
        if (scopes.Bindings.Count == 0)
            return;
        var service = services.GetRequiredService<PlaidWorkstationService>();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            foreach (var binding in scopes.Bindings)
            {
                try
                {
                    using var authority = FundScopeTenantAuthority.Enter(binding.TenantId, "configured financial triggers");
                    var trigger = await store.ClaimTriggerAsync(binding.Scope, binding.IntervalMinutes, stoppingToken).ConfigureAwait(false);
                    if (trigger is null)
                        continue;
                    var retry = true;
                    try
                    {
                        var request = new PlaidSyncRequest(binding.ItemId, SyncInvestments: false, SyncIdentity: false)
                        { CommandId = trigger.CommandId };
                        var outcome = await service.SyncGovernedAsync(request, true, trigger.Recovery, stoppingToken).ConfigureAwait(false);
                        retry = outcome.TransactionSync?.Status is not (FinancialSyncStatus.Completed or FinancialSyncStatus.NeedsReview
                            or FinancialSyncStatus.Blocked or FinancialSyncStatus.Cancelled);
                    }
                    finally
                    {
                        if (!stoppingToken.IsCancellationRequested)
                            await store.FinishTriggerAsync(binding.Scope, trigger, retry, stoppingToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    logger.LogWarning("Financial trigger deferred ({FailureCategory}). Inspect connection ownership and storage readiness.",
                        error.GetType().Name);
                }
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
