using System.Text.Json;
using Meridian.Backtesting;
using Meridian.Contracts.Api;
using Meridian.Contracts.Backtesting;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private static void MapBacktestSupportEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBacktestSupport), async (string? symbols, HttpContext context) =>
        {
            if (context.RequestServices.GetService<BacktestInstrumentSupportService>() is not { } service)
                return Results.Problem("Backtest support is not registered on this host.", statusCode: StatusCodes.Status501NotImplemented);

            var requested = BacktestInstrumentSupportService.Normalize((symbols ?? string.Empty).Split(','));
            if (requested.Count > BacktestInstrumentSupportService.MaxSymbols
                || requested.Any(static symbol => symbol.Length > 64 || symbol.Any(char.IsControl)))
            {
                return Results.Problem(
                    $"Ask for at most {BacktestInstrumentSupportService.MaxSymbols} symbols of at most 64 characters each.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            return Results.Json(
                await service.ReportAsync(requested, ct: context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .WithName("GetBacktestSupport").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<BacktestInstrumentSupportReportDto>(200)
        .Produces(400)
        .Produces(501);
    }
}
