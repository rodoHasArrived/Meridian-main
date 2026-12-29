using System.Data.Common;
using System.Text.Json;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.FundAccounts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.Integrations;

/// <summary>
/// Host-configured streams whose committed receipts may be delivered without provider access.
/// Recheck the tenant and account mappings before each delivery.
/// </summary>
public interface IFinancialActivityDelivery
{
    IReadOnlyList<FinancialSyncScope> Streams { get; }
    Task<FinancialMonitorScope> ResolveDeliveryAsync(FinancialSyncScope stream, CancellationToken ct);
}

/// <summary>Delivers committed changes independently of provider availability. No provider or ledger mutations.</summary>
public sealed class FinancialActivityDispatcher(IServiceProvider services, ILogger<FinancialActivityDispatcher> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var store = services.GetService<IFinancialSyncStore>();
        if (store is null)
            return;
        var streams = services.GetServices<IFinancialActivityDelivery>()
            .SelectMany(source => source.Streams.Select(stream => (source, stream))).ToArray();
        if (streams.Length == 0)
            return;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            foreach (var (source, stream) in streams)
            {
                try
                {
                    await DeliverAsync(store, source, stream, stoppingToken).ConfigureAwait(false);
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

    public static async Task<int> DeliverAsync(IFinancialSyncStore store, IFinancialActivityDelivery source,
        FinancialSyncScope stream, CancellationToken ct)
    {
        _ = stream.Key;
        if (!source.Streams.Contains(stream))
            throw new UnauthorizedAccessException();
        using var tenant = FundScopeTenantAuthority.Enter(stream.TenantId, "retained financial activity");
        var access = await source.ResolveDeliveryAsync(stream, ct).ConfigureAwait(false);
        if (access.Scope != stream)
            throw new UnauthorizedAccessException();
        var delivered = await DrainAsync(store, access, ct).ConfigureAwait(false);
        // A new statement may arrive without a new provider event. The store checks the account watermark.
        await store.ReassessBalancesAsync(access, "financial-balance-dispatcher", ct).ConfigureAwait(false);
        return delivered;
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
