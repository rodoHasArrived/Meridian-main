using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class FundStructureEndpoints
{
    private static void MapFinancialImpactEndpoints(WebApplication app)
    {
        var json = FinancialDependencyJsonContext.Default;
        var group = app.MapGroup("/api/fund-structure/reporting/impact")
            .WithTags("Reporting Impact").RequireWorkstationTenantScope();
        MapFinancialImpactRegister(group);
        group.MapPost("/simulations", (FinancialCorrectionRequestDto request, HttpContext context) =>
            HasReportingWorkflowPermission(context) || HasReportingApprovalPermission(context)
                ? FinancialImpactResult(context, FinancialCorrectionJsonContext.Default.FinancialCorrectionSimulationDto,
                    (service, access, ct) => service.SimulateAsync(request, access, ct), StatusCodes.Status201Created)
                : Task.FromResult(EndpointHelpers.Forbidden()))
            .WithName("SimulateFinancialCorrection")
            .RequireAnyPermission(UserPermission.ManageReporting, UserPermission.ApproveReporting, UserPermission.AdminMaintenance);
        group.MapGet("/simulations/{simulationId}", (string simulationId, HttpContext context) =>
            FinancialImpactResult(context, FinancialCorrectionJsonContext.Default.FinancialCorrectionSimulationDto,
                (service, access, ct) => service.GetSimulationAsync(simulationId, access, ct)))
            .WithName("GetFinancialCorrectionSimulation")
            .RequireAnyPermission(UserPermission.ViewReporting, UserPermission.ManageReporting,
                UserPermission.ApproveReporting, UserPermission.DeliverReporting, UserPermission.AdminMaintenance);
        group.MapPost("/dependencies", (FinancialDependencyRequestDto request, HttpContext context) =>
            FinancialImpactResult(context, json.FinancialDependencyResultDto, (service, access, ct) =>
                service.FindAsync(request, access, ct: ct)))
            .WithName("FindFinancialDependencies")
            .RequireAnyPermission(UserPermission.ViewReporting, UserPermission.ManageReporting,
                UserPermission.ApproveReporting, UserPermission.DeliverReporting, UserPermission.AdminMaintenance);
        group.MapPost("/dependencies/rebuild", (FinancialDependencyRequestDto request, HttpContext context) =>
            HasReportingWorkflowPermission(context)
                ? FinancialImpactResult(context, json.FinancialDependencyResultDto, (service, access, ct) =>
                    service.FindAsync(request, access, rebuild: true, ct))
                : Task.FromResult(EndpointHelpers.Forbidden()))
            .WithName("RebuildFinancialDependencies")
            .RequireAnyPermission(UserPermission.ManageReporting, UserPermission.AdminMaintenance);
    }

    private static async Task<IResult> FinancialImpactResult<T>(HttpContext context, JsonTypeInfo<T> json,
        Func<ReportingFinancialImpactService, ReportAccessQueryContext, CancellationToken, Task<T>> action,
        int statusCode = StatusCodes.Status200OK)
    {
        if (!HasReportingReadPermission(context))
            return EndpointHelpers.Forbidden();
        if (RequireReadyReportingDeployment(context, "Correction review requires authoritative reporting.") is { } unavailable)
            return unavailable;
        try
        {
            var service = context.RequestServices.GetService<ReportingFinancialImpactService>();
            if (service is null)
                return WorkspaceServiceUnavailable();
            return Results.Json(await action(service, BuildReportAccessQueryContext(context), context.RequestAborted)
                .ConfigureAwait(false), json, statusCode: statusCode);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ReportingGovernanceAuthorizationException)
        { return EndpointHelpers.Forbidden(); }
        catch (Exception ex) when (ex is KeyNotFoundException or ReportingGovernanceNotFoundException)
        { return Results.Problem("The requested evidence was not found.", statusCode: StatusCodes.Status404NotFound); }
        catch (ArgumentException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
        catch (ReportingGovernanceException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }
        catch (Exception ex) when (ex is LedgerValidationException or InvalidDataException or OverflowException)
        { return Results.Problem("The retained ledger evidence could not be verified.", statusCode: StatusCodes.Status409Conflict); }
        catch (Exception ex) when (ex is DbException or IOException or InvalidOperationException or JsonException or TimeoutException)
        { return Results.Problem("The reporting evidence is unavailable. Retry after recovery.", statusCode: StatusCodes.Status503ServiceUnavailable); }
    }
}
