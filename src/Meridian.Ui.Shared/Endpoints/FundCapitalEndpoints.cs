using System.Text.Json;
using Meridian.Application.FundStructure;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Fund capital previews: split a fund-level amount across participants, price a unit dealing on a
/// complete valuation, plan sleeve reservations against shared settled cash, net sleeve targets into
/// proposed trades for the account they share, allocate a declared
/// distribution to holders of record, build or restate investor unit statements, ladder capital
/// activity against settled cash by currency, and link a class time-weighted return. Each route
/// computes over the caller's inputs only; nothing is posted, retained, reserved or ordered.
/// </summary>
public static class FundCapitalEndpoints
{
    public static void MapFundCapitalEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup(string.Empty).RequireWorkstationTenantScope();

        group.MapPost(UiApiRoutes.FundCapitalAllocationPreview, (FundAmountAllocationRequest? request) =>
                Compute(() => FundAmountAllocator.Allocate(request!), jsonOptions))
            .WithTags("FundCapital")
            .WithName("PreviewFundCapitalAllocation")
            .RequireAnyPermission(UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .DeclareNonMutating("Splits the posted amount across the posted participants with FundAmountAllocator in memory; no journal, accrual or allocation record is written.")
            .Produces<FundAmountAllocationResult>();

        group.MapPost(UiApiRoutes.FundCapitalDealingStrikePreview, (FundDealingStrikeRequest? request) =>
                Compute(() => FundDealingStrikeCalculator.Strike(request!), jsonOptions))
            .WithTags("FundCapital")
            .WithName("PreviewFundCapitalDealingStrike")
            .RequireAnyPermission(UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .DeclareNonMutating("Prices the posted subscriptions and redemptions against the posted valuation with FundDealingStrikeCalculator in memory; no units are issued, no register changes and no journal is posted.")
            .Produces<FundDealingStrikeResult>();

        group.MapPost(UiApiRoutes.FundCapitalSleeveReservationPreview, (SleeveCapitalReservationPlanRequest? request) =>
                Compute(() => SleeveCapitalReservationPlanner.Plan(request!), jsonOptions))
            .WithTags("FundCapital")
            .WithName("PreviewFundCapitalSleeveReservations")
            .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageFundStructure, UserPermission.ViewLedgerReports)
            .DeclareNonMutating("Plans the posted sleeve reservations against the posted settled cash with SleeveCapitalReservationPlanner in memory; no cash moves, nothing is reserved and no order is authorized.")
            .Produces<SleeveCapitalReservationPlan>();

        group.MapPost(UiApiRoutes.FundCapitalSleeveRebalancePreview, (SleeveRebalancePlanRequest? request) =>
                Compute(() => SleeveTargetRebalancePlanner.Plan(request!), jsonOptions))
            .WithTags("FundCapital")
            .WithName("PreviewFundCapitalSleeveRebalance")
            .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageFundStructure, UserPermission.ViewLedgerReports)
            .DeclareNonMutating("Nets the posted sleeve targets against the posted holdings, working orders and settled cash with SleeveTargetRebalancePlanner in memory; no order is created, submitted or authorized and nothing is reserved.")
            .Produces<SleeveRebalancePlan>();

        group.MapPost(UiApiRoutes.FundCapitalDistributionPreview, (FundUnitDistributionRequest? request) =>
                Compute(() => FundUnitDistributionCalculator.Allocate(request!), jsonOptions))
            .WithTags("FundCapital")
            .WithName("PreviewFundCapitalDistribution")
            .RequireAnyPermission(UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .DeclareNonMutating("Allocates the posted declared distribution to holders of record from the posted unit movements with FundUnitDistributionCalculator in memory; no payable is posted, nothing is paid and no units are reinvested.")
            .Produces<FundUnitDistributionResult>();

        group.MapPost(UiApiRoutes.FundCapitalInvestorStatementPreview, (FundInvestorUnitStatementRequest? request) =>
                Compute(() => FundInvestorUnitStatementBuilder.Build(request!), jsonOptions))
            .WithTags("FundCapital")
            .WithName("PreviewFundCapitalInvestorStatement")
            .RequireAnyPermission(UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .DeclareNonMutating("Builds investor capital rollforwards from the posted unit movements, entitlements and NAV per unit with FundInvestorUnitStatementBuilder in memory; no statement is retained or published.")
            .Produces<FundInvestorUnitStatement>();

        group.MapPost(UiApiRoutes.FundCapitalInvestorStatementRestatementPreview, (FundInvestorUnitStatementRestatementRequest? request) =>
                Compute(() => FundInvestorUnitStatementRestatementPreview.Preview(request!), jsonOptions))
            .WithTags("FundCapital")
            .WithName("PreviewFundCapitalInvestorStatementRestatement")
            .RequireAnyPermission(UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .DeclareNonMutating("Rebuilds the retained and corrected investor statements in memory and lists the investors whose figures differ; neither statement is changed, retained or published.")
            .Produces<FundInvestorUnitStatementRestatement>();

        group.MapPost(UiApiRoutes.FundCapitalLiquidityLadderPreview, (FundCapitalLiquidityRequest? request) =>
                Compute(() => FundCapitalLiquidityLadderBuilder.Build(request!), jsonOptions))
            .WithTags("FundCapital")
            .WithName("PreviewFundCapitalLiquidityLadder")
            .RequireAnyPermission(UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .DeclareNonMutating("Ladders the posted settled cash, commitments, calls, receipts, subscriptions, redemptions and distributions by currency with FundCapitalLiquidityLadderBuilder in memory; no call is issued, no payable is posted and no cash moves.")
            .Produces<FundCapitalLiquidityLadder>();

        group.MapPost(UiApiRoutes.FundCapitalClassReturnPreview, (FundClassReturnRequest? request) =>
                Compute(() => FundClassTimeWeightedReturnCalculator.Calculate(request!), jsonOptions))
            .WithTags("FundCapital")
            .WithName("PreviewFundCapitalClassReturn")
            .RequireAnyPermission(UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .DeclareNonMutating("Chain-links the posted NAV per unit marks and per-unit distributions into a class time-weighted return with FundClassTimeWeightedReturnCalculator in memory; nothing is retained or published.")
            .Produces<FundClassReturnResult>();
    }

    private static IResult Compute<T>(Func<T> compute, JsonSerializerOptions jsonOptions)
    {
        try
        {
            return Results.Json(compute(), jsonOptions);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (Exception ex) when (ex is OverflowException or InvalidOperationException)
        {
            // Magnitudes beyond decimal range, or a split that could not conserve its source: refuse, never guess.
            return Results.BadRequest(new { error = "The inputs exceed the precision or range these calculations support; nothing was computed." });
        }
    }
}
