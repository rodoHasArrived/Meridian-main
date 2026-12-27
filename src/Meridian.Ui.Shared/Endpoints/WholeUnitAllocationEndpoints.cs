using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Instruments.Allocation;
using Meridian.Optimization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>Whole-unit allocation preview: a calculation over the posted inputs, with no order, posting or retained record.</summary>
public static class WholeUnitAllocationEndpoints
{
    public static void MapWholeUnitAllocationEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGroup(string.Empty).RequireWorkstationTenantScope()
            .MapPost(UiApiRoutes.PortfolioWholeUnitAllocationPreview, (WholeUnitAllocationPreviewRequest? request, HttpContext context, CancellationToken ct) =>
            {
                if (request is null)
                    return Results.BadRequest(new { error = "An allocation request is required." });
                var service = new WholeUnitAllocationPreviewService(
                    context.RequestServices.GetService<OptimizationEngine>() ?? OptimizationEngine.CreateDefault(),
                    context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System);
                return Results.Json(service.Preview(request, ct), jsonOptions);
            })
            .WithTags("Portfolio")
            .WithName("PreviewWholeUnitAllocation")
            .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageFundStructure, UserPermission.ViewLedgerReports)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .DeclareNonMutating("Sizes the posted target weights into whole quantities with WholeUnitAllocator in memory; no order is created, submitted or authorized and nothing is reserved or retained.")
            .Produces<WholeUnitAllocationPreviewResult>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status403Forbidden);
    }
}
