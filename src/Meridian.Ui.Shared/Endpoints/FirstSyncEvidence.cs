using Meridian.Application.Backfill;
using Meridian.Contracts.Plaid;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Finds the earliest finished sync the caller may see, for the getting-started checklist. It reads
/// what earlier syncs retained and contacts no broker, bank or data provider. Saved credentials, a
/// passed credential check, a failed attempt, a sandbox bank and generated prices are not a sync.
/// </summary>
internal static class FirstSyncEvidence
{
    private const string GeneratedPricesProviderId = "synthetic";

    public static async Task<DateTimeOffset?> FindAsync(HttpContext context, CancellationToken ct)
    {
        var found = new List<DateTimeOffset>();
        await CollectAsync("broker", BrokerAsync).ConfigureAwait(false);
        await CollectAsync("bank", BankAsync).ConfigureAwait(false);
        await CollectAsync("statement", StatementsAsync).ConfigureAwait(false);
        await CollectAsync("market data", MarketDataAsync).ConfigureAwait(false);
        return found.Count == 0 ? null : found.Min();

        // One unreadable source must not hide the checklist or a sync another source retained.
        async Task CollectAsync(string source, Func<HttpContext, CancellationToken, Task<IEnumerable<DateTimeOffset>>> read)
        {
            try
            {
                found.AddRange(await read(context, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(FirstSyncEvidence))
                    .LogWarning("First sync evidence from {Source} could not be read; failure type {FailureType}", source, ex.GetType().Name);
            }
        }
    }

    // ReportedAt is null after a failed sync and on a view kept before account state was recorded.
    private static async Task<IEnumerable<DateTimeOffset>> BrokerAsync(HttpContext context, CancellationToken ct) =>
        (await FundAccountEndpoints.ReadVisibleBrokerReportsAsync(context, ct).ConfigureAwait(false))
            .Select(static state => state.ReportedAt).OfType<DateTimeOffset>();

    private static async Task<IEnumerable<DateTimeOffset>> BankAsync(HttpContext context, CancellationToken ct)
    {
        if (!EndpointAuthorization.HasAnyPermission(context, UserPermission.ManageCredentials, UserPermission.ViewTrades, UserPermission.ViewDirectLending)
            || context.RequestServices.GetService<IPlaidIngestionService>() is not { } bank)
            return [];
        // A Plaid sandbox bank holds invented accounts and money.
        return (await bank.ListItemsAsync(ct).ConfigureAwait(false))
            .Where(static item => item.Environment != PlaidEnvironmentDto.Sandbox).Select(static item => item.LastSyncedAt).OfType<DateTimeOffset>();
    }

    // LastRunAtUtc moves only when a statement was accepted. A failed attempt leaves it alone.
    private static async Task<IEnumerable<DateTimeOffset>> StatementsAsync(HttpContext context, CancellationToken ct)
    {
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!EndpointAuthorization.HasAnyPermission(context, UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster,
                UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
            || string.IsNullOrWhiteSpace(tenant.TenantId) || string.IsNullOrWhiteSpace(tenant.CompanyId)
            || context.RequestServices.GetService<IStatementFetchScheduleStore>() is not { } schedules)
            return [];
        return (await schedules.ListAsync(ct).ConfigureAwait(false))
            .Where(schedule => ReconciliationWorkstationEndpoints.IsStatementFetchScheduleOwnedBy(schedule, tenant))
            .Select(static schedule => schedule.LastRunAtUtc).OfType<DateTimeOffset>();
    }

    // The receipt names the sources that answered and is withheld from other tenants. Without it a
    // run cannot be tied to a real source.
    private static Task<IEnumerable<DateTimeOffset>> MarketDataAsync(HttpContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var last = EndpointAuthorization.HasAnyPermission(context, UserPermission.ViewHistoricalData, UserPermission.TriggerBackfill)
            ? context.RequestServices.GetService<BackfillCoordinator>()?.TryReadLast()?
                .ForTenant(HttpContextWorkstationTenantContextAccessor.Resolve(context).TenantId)
            : null;
        var answered = last is { Success: true, BarsWritten: > 0, ProviderProvenance: { } receipt }
            && !receipt.Providers.IsDefaultOrEmpty
            && receipt.Providers.Any(static source => source.ResponsesWithData > 0
                && !string.Equals(source.ProviderId, GeneratedPricesProviderId, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult<IEnumerable<DateTimeOffset>>(answered ? [last!.CompletedUtc] : []);
    }
}
