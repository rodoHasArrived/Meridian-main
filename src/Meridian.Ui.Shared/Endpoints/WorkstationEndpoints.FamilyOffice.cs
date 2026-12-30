using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Contracts;
using Meridian.Ui.Shared.Serialization;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private static void MapFamilyOfficeEndpoints(RouteGroupBuilder group)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationFamilyOfficeOverview), async Task<IResult> (HttpContext context, Guid? familyOfficeId) =>
        {
            var service = context.RequestServices.GetService<FamilyOfficeReadService>();
            if (service is null)
            {
                return Results.Problem("Family-office read service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            DateOnly? ownershipAsOf = null;
            if (context.Request.Query.TryGetValue("asOf", out var asOfText))
            {
                if (asOfText.Count != 1 || !DateOnly.TryParseExact(asOfText[0], "yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed)
                    || parsed > DateOnly.FromDateTime(DateTime.UtcNow))
                    return Results.Problem("asOf must be a non-future date in YYYY-MM-DD form for ownership structure.", statusCode: 400);
                ownershipAsOf = parsed;
            }
            var overview = await service.GetOverviewAsync(context.RequestAborted, familyOfficeId, ownershipAsOf).ConfigureAwait(false);
            return Results.Json(overview, FamilyOfficeJsonContext.Default.FamilyOfficeOverviewDto);
        })
        .WithName("GetWorkstationFamilyOfficeOverview").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, UserPermission.ManageFundStructure, UserPermission.AdminMaintenance)
        .WithTags("Workstation Family Office")
        .Produces<FamilyOfficeOverviewDto>(200)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationFamilyOfficeReturns), async Task<IResult> (HttpContext context, Guid? familyOfficeId) =>
        {
            var service = context.RequestServices.GetService<FamilyOfficeReadService>();
            if (service is null)
                return Results.Problem("Family-office read service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            if (!FundAccountEndpoints.TryReadCashWindow(context.Request.Query, out var from, out var to))
                return Results.Problem("Use ordered UTC dates in yyyy-MM-dd format with a representable following day.", statusCode: 400);

            // Account history is memoized only within this request. Re-read revisions and pairings on refresh.
            context.Response.Headers.CacheControl = "private, no-store";
            // Balances and deposits over time need the same access as each account's own performance read.
            var returns = await service.GetReturnsAsync(
                accountId => FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(accountId, context),
                from, to, familyOfficeId, context.RequestAborted).ConfigureAwait(false);
            return returns is null ? EndpointHelpers.Forbidden()
                : Results.Json(returns, FamilyOfficeJsonContext.Default.FamilyReturnsDto);
        })
        .WithName("GetWorkstationFamilyOfficeReturns").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, UserPermission.ManageFundStructure, UserPermission.AdminMaintenance)
        .WithDescription("Time-weighted and money-weighted returns for the household, each owner and each account, from retained balances and confirmed cash activity. No broker is contacted.")
        .WithTags("Workstation Family Office")
        .Produces<FamilyReturnsDto>(200)
        .Produces(400)
        .Produces(403)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationFamilyOfficeBalanceSheet), async Task<IResult> (HttpContext context, Guid? familyOfficeId) =>
        {
            var service = context.RequestServices.GetService<FamilyOfficeReadService>();
            if (service is null)
            {
                return Results.Problem("Family-office read service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var balanceSheet = await service.GetBalanceSheetAsync(context.RequestAborted, familyOfficeId).ConfigureAwait(false);
            return Results.Json(balanceSheet, FamilyOfficeJsonContext.Default.FamilyOfficeBalanceSheetResponseDto);
        })
        .WithName("GetWorkstationFamilyOfficeBalanceSheet").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, UserPermission.ManageFundStructure, UserPermission.AdminMaintenance)
        .WithTags("Workstation Family Office")
        .Produces<FamilyOfficeBalanceSheetResponseDto>(200)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationFamilyOfficeEntities), async Task<IResult> (HttpContext context, Guid? familyOfficeId) =>
        {
            var service = context.RequestServices.GetService<FamilyOfficeReadService>();
            if (service is null)
            {
                return Results.Problem("Family-office read service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var entities = await service.GetEntitiesAsync(context.RequestAborted, familyOfficeId).ConfigureAwait(false);
            return Results.Json(entities, FamilyOfficeJsonContext.Default.FamilyOfficeEntitiesResponseDto);
        })
        .WithName("GetWorkstationFamilyOfficeEntities").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, UserPermission.ManageFundStructure, UserPermission.AdminMaintenance)
        .WithTags("Workstation Family Office")
        .Produces<FamilyOfficeEntitiesResponseDto>(200)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationFamilyOfficeOwnershipGraph), async Task<IResult> (HttpContext context, Guid? familyOfficeId) =>
        {
            var service = context.RequestServices.GetService<FamilyOfficeReadService>();
            if (service is null)
            {
                return Results.Problem("Family-office read service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var ownershipGraph = await service.GetOwnershipGraphAsync(context.RequestAborted, familyOfficeId).ConfigureAwait(false);
            return Results.Json(ownershipGraph, FamilyOfficeJsonContext.Default.FamilyOfficeOwnershipGraphResponseDto);
        })
        .WithName("GetWorkstationFamilyOfficeOwnershipGraph").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, UserPermission.ManageFundStructure, UserPermission.AdminMaintenance)
        .WithTags("Workstation Family Office")
        .Produces<FamilyOfficeOwnershipGraphResponseDto>(200)
        .Produces(501);
    }
}
