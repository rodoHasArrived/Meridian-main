using System.Globalization;
using Meridian.Backtesting.PriceChanges;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    /// <summary>Lists the caller's retained research whose recorded data covers a symbol on given dates. Runs nothing.</summary>
    private static void MapResearchUsingPriceEndpoint(RouteGroupBuilder group)
        => group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationResearchUsingPrice), async (HttpContext context) =>
        {
            if (context.RequestServices.GetService<ResearchUsingPriceService>() is not { } service)
                return Results.Problem("Retained research is not available on this host.", statusCode: StatusCodes.Status501NotImplemented);
            var dates = new List<DateOnly>();
            foreach (var value in context.Request.Query["date"])
            {
                if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    return Results.BadRequest(new { error = "Give each date as yyyy-MM-dd." });
                if (!dates.Contains(date))
                    dates.Add(date);
            }

            var scope = ResolveStrategyRunReadScope(context);
            try
            {
                return Results.Json(
                    await service.FindAsync(scope.TenantId!, scope.CompanyId!, context.Request.Query["symbol"].ToString(), dates, context.RequestAborted).ConfigureAwait(false),
                    ResearchUsingPriceJsonContext.Default.ResearchUsingPriceReport);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("GetResearchUsingPrice").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<ResearchUsingPriceReport>(200)
        .Produces(400)
        .Produces(403)
        .Produces(501);
}
