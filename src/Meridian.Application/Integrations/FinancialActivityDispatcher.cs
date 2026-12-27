using System.Data.Common;
using System.Text.Json;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.FundAccounts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.Integrations;

/// <summary>Delivers committed changes independently of provider availability. No provider or ledger mutations.</summary>
public sealed class FinancialActivityDispatcher(IServiceProvider services, ILogger<FinancialActivityDispatcher> logger)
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

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            foreach (var binding in scopes.Bindings)
            {
                try
                {
                    using var tenant = FundScopeTenantAuthority.Enter(binding.TenantId, "retained financial activity");
                    var access = await scopes.DeliveryScopeAsync(binding.ItemId, stoppingToken).ConfigureAwait(false);
                    await DrainAsync(store, access, stoppingToken).ConfigureAwait(false);
                    // Statements can arrive without a new provider event. The store checks the
                    // account watermark before loading revisions or writing any assessment.
                    await store.ReassessBalancesAsync(access, "financial-balance-dispatcher", stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    logger.LogWarning("Financial activity delivery deferred ({FailureCategory}). Inspect account scope and delivery health.",
                        error.GetType().Name);
                }
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    public static async Task<int> DrainAsync(IFinancialSyncStore store, FinancialMonitorScope access, CancellationToken ct)
    {
        var completed = 0;
        for (var i = 0; i < 32; i++)
        {
            ct.ThrowIfCancellationRequested();
            var claim = await store.ClaimActivityAsync(access, ct).ConfigureAwait(false);
            if (claim is null)
                break;
            try
            {
                await store.CompleteActivityAsync(access, claim, ct).ConfigureAwait(false);
                completed++;
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or DbException or TimeoutException
                or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                await store.FailActivityAsync(access, claim, error is InvalidDataException or JsonException, ct)
                    .ConfigureAwait(false);
            }
        }
        return completed;
    }
}
