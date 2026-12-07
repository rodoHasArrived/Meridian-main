using System.Text.Json;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    /// <summary>
    /// Read-only reconciliation of two ledger books of one reporting entity (for example a Primary
    /// and a GAAP book) at a cutoff. Differences are attributed to shared economic events; anything
    /// unattributed stays an explicit residual. Nothing is posted, restated or translated.
    /// </summary>
    private static void MapBasisReconciliationEndpoint(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var exactJson = new JsonSerializerOptions(jsonOptions);
        exactJson.Converters.Insert(0, new AccountOversightDecimalJsonConverter());
        app.MapGet("/api/ledger/books/{ledgerBookId:guid}/basis-reconciliation", async (
            Guid ledgerBookId, Guid? comparisonBookId, DateTimeOffset? asOf, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!HasAccountingPackageTenantScope(tenant) || !EndpointAuthorization.TryResolveActor(context, out _))
                return EndpointHelpers.Forbidden();
            if (comparisonBookId is not { } comparison || comparison == Guid.Empty || comparison == ledgerBookId)
                return Results.BadRequest(new { error = "Supply a comparisonBookId that identifies a different ledger book." });
            var journalStore = ResolveJournalStore(context);
            var tenancy = context.RequestServices.GetService<IFundProfileTenancyRegistry>();
            if (journalStore is null || tenancy is null)
                return Results.Problem("Authoritative posted ledger and retained ownership services are required.", statusCode: 503);
            try
            {
                if (!await CanAccessPreparationBookAsync(context, ledgerBookId).ConfigureAwait(false)
                    || !await CanAccessPreparationBookAsync(context, comparison).ConfigureAwait(false))
                    return EndpointHelpers.Forbidden();
                var service = new LedgerBasisReconciliationService(journalStore, tenancy);
                var result = await service.GetAsync(tenant.TenantId!, tenant.CompanyId!, ledgerBookId, comparison,
                    asOf ?? DateTimeOffset.UtcNow, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, exactJson);
            }
            catch (UnauthorizedAccessException) { return EndpointHelpers.Forbidden(); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "A ledger book is unavailable." }); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or ArithmeticException or System.Data.Common.DbException)
            {
                return Results.Problem("The retained books could not be safely reconciled. Refresh or restore the retained ledger source.", statusCode: 503);
            }
        }).WithName("GetLedgerBasisReconciliation")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending,
                UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .Produces<LedgerBasisReconciliationDto>(200).Produces(400).Produces(403).Produces(404).Produces(503);
    }
}
