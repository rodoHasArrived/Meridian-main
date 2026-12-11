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
/// complete valuation, and plan sleeve reservations against shared settled cash. Each route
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
    }
}
