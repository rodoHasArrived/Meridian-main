using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public sealed record SourceCoverageAction(string SnapshotId, string ExceptionId, string? Rationale);

public static partial class WorkstationEndpoints
{
    private static void MapSourceCoverageEndpoints(RouteGroupBuilder group)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationSourceCoverage), async (HttpContext context, string fundProfileId, Guid ledgerBookId,
            Guid fundAccountId, Guid periodId, string? snapshotId) =>
        {
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!await OwnsCoverageAsync(context, fundProfileId))
                return EndpointHelpers.Forbidden();
            var scope = new CloseReadinessScopeDto(fundProfileId, ledgerBookId, fundAccountId, null, periodId.ToString("D"));
            var ct = context.RequestAborted;
            var snapshot = snapshotId == null
                ? await context.RequestServices.GetRequiredService<StatementCoverageService>()
                    .ReadAsync(scope, tenant.TenantId, tenant.CompanyId, ct)
                : (await context.RequestServices.GetRequiredService<SourceCoverageStore>().LoadAsync(ct)).Snapshots
                    .SingleOrDefault(s => s.Id == snapshotId && s.Period.TenantId == tenant.TenantId
                        && s.Period.CompanyId == tenant.CompanyId && s.Period.Scope.FundProfileId == fundProfileId
                        && s.Period.Scope.LedgerBookId == ledgerBookId && s.Period.Scope.AccountingPeriodId == periodId
                        && s.SelectedAccount == fundAccountId);
            return snapshot == null ? Results.NotFound(new { scope, complete = false, canClose = false }) : Results.Ok(snapshot);
        }).WithName("ReadSourceCoverage").RequireAnyPermission(UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports);

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationSourceCoverageExpectations), async (HttpContext context, string fundProfileId, Guid ledgerBookId,
            Guid periodId, ExpectedSource source) =>
        {
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!await OwnsCoverageAsync(context, fundProfileId))
                return EndpointHelpers.Forbidden();
            try
            {
                var books = context.RequestServices.GetRequiredService<ILedgerBookService>();
                var periods = await books.ListPeriodsAsync(new LedgerPeriodQuery(ledgerBookId, fundProfileId), context.RequestAborted);
                var ledgerPeriod = periods.Single(p => p.PeriodId == periodId && p.LedgerBookId == ledgerBookId);
                var period = new CoveragePeriod(tenant.TenantId!, tenant.CompanyId!,
                    new StatementAccountingScope(fundProfileId, ledgerBookId, periodId, ledgerPeriod.EndDate), ledgerPeriod.StartDate);
                await context.RequestServices.GetRequiredService<StatementCoverageService>()
                    .DeclareAsync(period, source, tenant.Actor!, context.RequestAborted);
                return Results.NoContent();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Results.BadRequest("Verify source binding, dataset, schedule, deadline and exact ledger period.");
            }
        }).WithName("DeclareSourceCoverage").RequirePermission(UserPermission.ManageLedgerReports);

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationSourceCoverageAccept), (HttpContext context, SourceCoverageAction action)
            => ApplyCoverageActionAsync(context, action, false))
            .WithName("AcceptSourceCoverageException").RequirePermission(UserPermission.ManageLedgerReports);
        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationSourceCoverageBackfill), (HttpContext context, SourceCoverageAction action)
            => ApplyCoverageActionAsync(context, action, true))
            .WithName("BackfillSourceCoverage").RequirePermission(UserPermission.ManageLedgerReports);
    }

    private static async Task<bool> OwnsCoverageAsync(HttpContext context, string fundProfileId)
    {
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (EndpointAuthorization.IsNonSessionPrincipal(context) || !tenant.HasTenantScope
            || !TenantReadPredicate.IsResolvedTenant(tenant.CompanyId) || string.IsNullOrWhiteSpace(tenant.Actor))
            return false;
        var registry = context.RequestServices.GetRequiredService<IFundProfileTenancyRegistry>();
        var owner = await registry.ResolveAsync(fundProfileId, context.RequestAborted);
        return owner?.IsHeldBy(tenant.TenantId) == true && owner.CompanyId == tenant.CompanyId;
    }

    private static async Task<IResult> ApplyCoverageActionAsync(HttpContext context, SourceCoverageAction action, bool backfill)
    {
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        var ct = context.RequestAborted;
        var store = context.RequestServices.GetRequiredService<SourceCoverageStore>();
        var retained = (await store.LoadAsync(ct)).Snapshots.SingleOrDefault(s => s.Id == action.SnapshotId
            && s.Period.TenantId == tenant.TenantId && s.Period.CompanyId == tenant.CompanyId);
        if (retained == null || !await OwnsCoverageAsync(context, retained.Period.Scope.FundProfileId))
            return EndpointHelpers.Forbidden();
        var scope = retained.Period.Scope;
        var service = context.RequestServices.GetRequiredService<StatementCoverageService>();
        var current = await service.ReadAsync(new(scope.FundProfileId, scope.LedgerBookId, retained.SelectedAccount,
            null, scope.AccountingPeriodId.ToString("D")), tenant.TenantId, tenant.CompanyId, ct);
        if (current?.Id != retained.Id)
            return Results.Conflict("Source coverage changed. Refresh the evidence.");
        try
        {
            if (backfill)
            {
                if (!HasReconciliationMutationPermission(context))
                    return EndpointHelpers.Forbidden();
                var schedule = await service.BackfillTargetAsync(current, action.ExceptionId, ct);
                var result = await context.RequestServices.GetRequiredService<StatementFetchScheduleRunner>().BackfillAsync(schedule, ct);
                return result == null ? Results.Conflict("Delivery refused. Review retained schedule evidence.") : Results.Ok(result);
            }
            if (string.IsNullOrWhiteSpace(action.Rationale))
                return Results.BadRequest("A reason for accepting the exception is required.");
            await store.AcceptAsync(current, action.ExceptionId, tenant.Actor!, action.Rationale, ct);
            return Results.NoContent();
        }
        catch (InvalidOperationException)
        {
            return Results.Conflict("Refresh the exception and verify its source schedule.");
        }
    }
}
