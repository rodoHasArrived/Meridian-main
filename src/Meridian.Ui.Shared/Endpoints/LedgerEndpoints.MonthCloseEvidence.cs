using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Serialization;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    private static void MapMonthCloseEvidence(WebApplication app)
    {
        app.MapGet(UiApiRoutes.LedgerMonthCloseEvidence, async (
            Guid ledgerBookId, Guid periodId, long periodVersion, bool? history, Guid? referenceId, int? offset, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!HasLedgerReadPermission(context) || !HasAccountingPackageTenantScope(tenant)
                || !TryResolveActor(context, out _) || EndpointAuthorization.IsNonSessionPrincipal(context))
                return EndpointHelpers.Forbidden();
            if (periodVersion < 1 || offset is < 0 || referenceId == Guid.Empty || ledgerBookId == Guid.Empty || periodId == Guid.Empty)
                return Results.BadRequest(new { error = "Use a positive lock version, a non-negative offset and valid identifiers." });

            var store = ResolveJournalStore(context);
            if (store is not IAtomicLedgerPeriodCloseStore snapshots || ResolveService(context) is null
                || context.RequestServices.GetService<IFundProfileTenancyRegistry>() is null)
                return ServiceUnavailable("A ledger with retained close snapshots and book ownership is required.");
            try
            {
                if (await ResolveAccessiblePreparationBookAsync(context, ledgerBookId).ConfigureAwait(false) is null)
                    return Results.NotFound();
                var ct = context.RequestAborted;
                var period = await store.GetPeriodAsync(periodId, ct).ConfigureAwait(false);
                if (period is null || period.LedgerBookId != ledgerBookId || period.PeriodId != periodId)
                    return Results.NotFound();
                if (period.Status != "HardClosed" || period.Version != periodVersion)
                    return Results.Problem("The month is no longer locked at this version. Check the month again.", statusCode: 409);
                var snapshot = await snapshots.GetCloseSnapshotAsync(periodId, periodVersion, ct).ConfigureAwait(false);
                if (snapshot is null)
                    return Results.NotFound();
                var result = MonthCloseEvidence.Read(period, snapshot, history ?? false, referenceId, offset ?? 0, ct);
                // A reopen can commit while a large snapshot is being read and verified.
                var current = await store.GetPeriodAsync(periodId, ct).ConfigureAwait(false);
                if (current?.LedgerBookId != ledgerBookId || current.PeriodId != periodId ||
                    current.Status != "HardClosed" || current.Version != periodVersion)
                    return Results.Problem("The lock changed during review. Check the month again.", statusCode: 409);
                return Results.Json(result, MonthCloseEvidenceJsonContext.Default.LedgerMonthCloseEvidenceDto);
            }
            catch (UnauthorizedAccessException)
            {
                return EndpointHelpers.Forbidden();
            }
            catch (Exception ex) when (ex is InvalidDataException or LedgerValidationException or JsonException)
            {
                return Results.Problem("The retained close could not be verified. Review the lock with a ledger administrator.", statusCode: 409);
            }
            catch (NotSupportedException)
            {
                return ServiceUnavailable("This ledger does not support retained close snapshots.");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or System.Data.Common.DbException)
            {
                return Results.Problem("The ledger could not read the retained close.", statusCode: 503);
            }
        }).WithName("GetLedgerMonthCloseEvidence")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending,
                UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .Produces<LedgerMonthCloseEvidenceDto>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(501).Produces(503);
    }
}
