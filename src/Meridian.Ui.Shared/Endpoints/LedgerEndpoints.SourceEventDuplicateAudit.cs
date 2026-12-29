using System.Text.Json;
using Meridian.Identity.Auth;
using Meridian.Storage.Ledger;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    /// <summary>
    /// Read-only audit of retained journals that share a source event inside one ledger book, used to
    /// decide whether book-scoped source-event uniqueness can be enforced in storage. Changes nothing.
    /// </summary>
    private static void MapSourceEventDuplicateAuditEndpoint(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet("/api/ledger/books/{ledgerBookId:guid}/source-event-duplicates", async (Guid ledgerBookId, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!HasAccountingPackageTenantScope(tenant) || !EndpointAuthorization.TryResolveActor(context, out _))
                return EndpointHelpers.Forbidden();
            if (ResolveJournalStore(context) is not ILedgerSourceEventDuplicateAudit audit)
                return Results.Problem("The source-event duplicate audit requires the authoritative posted ledger.", statusCode: 503);
            try
            {
                if (!await CanAccessPreparationBookAsync(context, ledgerBookId).ConfigureAwait(false))
                    return EndpointHelpers.Forbidden();
                var groups = await audit.ListBookSourceEventDuplicatesAsync(ledgerBookId, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(groups, jsonOptions);
            }
            catch (UnauthorizedAccessException) { return EndpointHelpers.Forbidden(); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or ArgumentException or System.Data.Common.DbException)
            {
                return Results.Problem("The retained journals could not be audited.", statusCode: 503);
            }
        }).WithName("GetLedgerBookSourceEventDuplicates")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .Produces<LedgerSourceEventDuplicateGroup[]>(200).Produces(403).Produces(503);
    }
}
