using Meridian.Execution.Events;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    /// <summary>
    /// The booking evidence for one order, for a caller who may read the ledger book this host posts
    /// fills to. Applies the same checks as the execution lineage read: ledger permission, a signed-in
    /// session, tenant and company scope, and ownership of the book. A caller who fails one learns only
    /// that the booking was not checked, never what the ledger holds.
    /// </summary>
    internal static async Task<OrderBookingEvidence> ReadOrderBookingAsync(HttpContext context, JournalOrder order)
    {
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!HasLedgerReadPermission(context)
            || !EndpointAuthorization.TryResolveActor(context, out _)
            || context.Items.ContainsKey(ApiKeyMiddleware.ApiKeyPrincipalKey)
            || context.Items.ContainsKey(LoginSessionMiddleware.AnonymousPrincipalKey)
            || !HasAccountingPackageTenantScope(tenant))
        {
            return OrderBookingEvidence.NotChecked("You need permission to read the ledger to see how these fills were booked.");
        }

        var services = context.RequestServices;
        if (services.GetService<TradeFillLedgerPostingContext>() is not { } posting)
            return OrderBookingEvidence.NotChecked("Fills are not posted to a ledger from this host, so there is no ledger to check here.");
        if (ResolveJournalStore(context) is not { } journalStore || ResolveService(context) is null)
            return OrderBookingEvidence.NotChecked("The ledger these fills post to cannot be read from here.");
        try
        {
            if (!await CanAccessPreparationBookAsync(context, posting.LedgerBookId).ConfigureAwait(false))
                return OrderBookingEvidence.NotChecked("You need permission to read the ledger to see how these fills were booked.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !context.RequestAborted.IsCancellationRequested)
        {
            BookingLogger(services).LogWarning(ex, "Access to the fill posting ledger book could not be established.");
            return OrderBookingEvidence.NotChecked("The ledger could not be read. Try again, or look the order up in Accounting.");
        }

        return await new OrderBookingReader(posting.LedgerBookId, journalStore,
            services.GetService<ITradeFillAccountingHandoffStatusSource>(), BookingLogger(services))
            .ReadAsync(order, context.RequestAborted).ConfigureAwait(false);
    }

    private static ILogger BookingLogger(IServiceProvider services) =>
        services.GetRequiredService<ILoggerFactory>().CreateLogger("Meridian.Ui.Shared.Endpoints.OrderBooking");
}
