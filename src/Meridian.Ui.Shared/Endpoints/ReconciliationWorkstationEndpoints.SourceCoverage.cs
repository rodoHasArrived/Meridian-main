using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc;

using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

public sealed record SourceCoverageAction(string SnapshotId, string ExceptionId, string? Rationale);

internal static partial class ReconciliationWorkstationEndpoints
{
    private static void MapSourceCoverageEndpoints(RouteGroupBuilder group)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationSourceCoverage), async (HttpContext context, string fundProfileId, Guid ledgerBookId,
            Guid fundAccountId, Guid periodId, string? snapshotId,
            [FromServices] IFundProfileTenancyRegistry? registry,
            [FromServices] StatementCoverageService? service,
            [FromServices] SourceCoverageStore? store) =>
        {
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!await OwnsCoverageAsync(context, registry, fundProfileId))
                return EndpointHelpers.Forbidden();
            var scope = new CloseReadinessScopeDto(fundProfileId, ledgerBookId, fundAccountId, null, periodId.ToString("D"));
            var ct = context.RequestAborted;
            if (snapshotId == null ? service is null : store is null)
                return Results.Problem("Source coverage is unavailable.", statusCode: 503);
            var snapshot = snapshotId == null
                ? await service!
                    .ReadAsync(scope, tenant.TenantId, tenant.CompanyId, ct)
                : (await store!.LoadAsync(ct)).Snapshots
                    .SingleOrDefault(s => s.Id == snapshotId && s.Period.TenantId == tenant.TenantId
                        && s.Period.CompanyId == tenant.CompanyId && s.Period.Scope.FundProfileId == fundProfileId
                        && s.Period.Scope.LedgerBookId == ledgerBookId && s.Period.Scope.AccountingPeriodId == periodId
                        && s.SelectedAccount == fundAccountId);
            return snapshot == null ? Results.NotFound(new { scope, complete = false, canClose = false }) : Results.Ok(snapshot);
        }).WithName("ReadSourceCoverage").RequireAnyPermission(UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports);

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationSourceCoverageExpectations), async (HttpContext context, string fundProfileId, Guid ledgerBookId,
            Guid periodId, ExpectedSource source,
            [FromServices] IFundProfileTenancyRegistry? registry,
            [FromServices] StatementCoverageService? service,
            [FromServices] ILedgerBookService? books) =>
        {
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!await OwnsCoverageAsync(context, registry, fundProfileId))
                return EndpointHelpers.Forbidden();
            if (books is null || service is null)
                return Results.Problem("Source coverage is unavailable.", statusCode: 503);
            try
            {
                var periods = await books.ListPeriodsAsync(new LedgerPeriodQuery(ledgerBookId, fundProfileId), context.RequestAborted);
                var ledgerPeriod = periods.Single(p => p.PeriodId == periodId && p.LedgerBookId == ledgerBookId);
                var period = new CoveragePeriod(tenant.TenantId!, tenant.CompanyId!,
                    new StatementAccountingScope(fundProfileId, ledgerBookId, periodId, ledgerPeriod.EndDate), ledgerPeriod.StartDate);
                await service
                    .DeclareAsync(period, source, tenant.Actor!, context.RequestAborted);
                return Results.NoContent();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Results.BadRequest("Verify source binding, dataset, schedule, deadline and exact ledger period.");
            }
        }).WithName("DeclareSourceCoverage").RequirePermission(UserPermission.ManageLedgerReports);

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationSourceCoverageAccept), (HttpContext context, SourceCoverageAction action,
                [FromServices] SourceCoverageStore? store, [FromServices] StatementCoverageService? service,
                [FromServices] IFundProfileTenancyRegistry? registry)
            => ApplyCoverageActionAsync(context, action, store, service, registry, false, null))
            .WithName("AcceptSourceCoverageException").RequirePermission(UserPermission.ManageLedgerReports);
        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationSourceCoverageBackfill), (HttpContext context, SourceCoverageAction action,
                [FromServices] SourceCoverageStore? store, [FromServices] StatementCoverageService? service,
                [FromServices] IFundProfileTenancyRegistry? registry,
                [FromServices] StatementFetchScheduleRunner? runner)
            => ApplyCoverageActionAsync(context, action, store, service, registry, true, runner))
            .WithName("BackfillSourceCoverage").RequirePermission(UserPermission.ManageLedgerReports);
    }

    private static async Task<bool> OwnsCoverageAsync(HttpContext context, IFundProfileTenancyRegistry? registry, string fundProfileId)
    {
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (registry is null || EndpointAuthorization.IsNonSessionPrincipal(context) || !tenant.HasTenantScope
            || !TenantReadPredicate.IsResolvedTenant(tenant.CompanyId) || string.IsNullOrWhiteSpace(tenant.Actor))
            return false;
        var owner = await registry.ResolveAsync(fundProfileId, context.RequestAborted);
        return owner?.IsHeldBy(tenant.TenantId) == true && owner.CompanyId == tenant.CompanyId;
    }

    private static async Task<IResult> ApplyCoverageActionAsync(HttpContext context, SourceCoverageAction action,
        SourceCoverageStore? store, StatementCoverageService? service, IFundProfileTenancyRegistry? registry,
        bool backfill, StatementFetchScheduleRunner? runner)
    {
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        var ct = context.RequestAborted;
        if (registry is null || EndpointAuthorization.IsNonSessionPrincipal(context) || !tenant.HasTenantScope
            || !TenantReadPredicate.IsResolvedTenant(tenant.CompanyId) || string.IsNullOrWhiteSpace(tenant.Actor))
            return EndpointHelpers.Forbidden();
        if (store is null || service is null)
            return Results.Problem("Source coverage is unavailable.", statusCode: 503);
        var retained = (await store.LoadAsync(ct)).Snapshots.SingleOrDefault(s => s.Id == action.SnapshotId
            && s.Period.TenantId == tenant.TenantId && s.Period.CompanyId == tenant.CompanyId);
        if (retained == null || !await OwnsCoverageAsync(context, registry, retained.Period.Scope.FundProfileId))
            return EndpointHelpers.Forbidden();
        var scope = retained.Period.Scope;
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
                if (runner is null)
                    return Results.Problem("Statement backfill is unavailable.", statusCode: 503);
                var schedule = await service.BackfillTargetAsync(current, action.ExceptionId, ct);
                var (result, refusal) = await runner.BackfillAsync(schedule, ct);
                return result == null ? Results.Conflict(refusal) : Results.Ok(result);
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
