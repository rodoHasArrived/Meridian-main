using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Api;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    private static void MapStatementAccountingEndpoints(WebApplication app)
    {
        app.MapGet(UiApiRoutes.LedgerStatementAccounting, (
            HttpContext context, string fundProfileId, Guid ledgerBookId, Guid fundAccountId, Guid entityId, Guid periodId) =>
            StatementAccountingAsync(context, null, async (service, tenant, company, actor, ct) =>
            {
                var workspace = await service.GetAsync(new(fundProfileId, ledgerBookId, fundAccountId, entityId.ToString("D"),
                    periodId.ToString("D")), tenant, company, ct).ConfigureAwait(false);
                var canManage = EndpointAuthorization.HasAnyPermission(context, UserPermission.AdminMaintenance, UserPermission.ManageLedgerReports);
                return Results.Json(workspace with
                {
                    Actor = actor,
                    CanManage = canManage,
                    CanApprove = canManage && (HasLedgerCertificationPermission(context) || TryResolveControllerRole(context, out _))
                }, StatementAccountingJsonContext.Default.StatementAccountingWorkspace);
            }))
            .WithName("GetLedgerStatementAccounting")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageLedgerReports, UserPermission.ViewLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .Produces<StatementAccountingWorkspace>().Produces(400).Produces(403).Produces(409).Produces(503);

        app.MapPost(UiApiRoutes.LedgerStatementAccountingSimulation, (
            HttpContext context, StatementAccountingSimulationRequest request) =>
            StatementAccountingAsync(context, null, async (service, tenant, company, actor, ct) =>
            {
                var preview = await service.SimulateAsync(request, tenant, company, actor, ct).ConfigureAwait(false);
                return Results.Json(preview, StatementAccountingJsonContext.Default.StatementAccountingSimulation);
            }))
            .WithName("SimulateLedgerStatementAccounting")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageLedgerReports, UserPermission.ViewLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .Produces<StatementAccountingSimulation>().Produces(400).Produces(403).Produces(409).Produces(503);

        app.MapPost(UiApiRoutes.LedgerStatementAccountingCommands, (
            HttpContext context, StatementAccountingCommand request) =>
            StatementAccountingAsync(context, request.Action, async (service, tenant, company, actor, ct) =>
            {
                var receipt = await service.ExecuteAsync(request, tenant, company, actor, ct).ConfigureAwait(false);
                return Results.Json(receipt, StatementAccountingJsonContext.Default.StatementAccountingResult);
            }))
            .WithName("ExecuteLedgerStatementAccounting")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .Produces<StatementAccountingResult>().Produces(400).Produces(403).Produces(409).Produces(503);
    }

    private static async Task<IResult> StatementAccountingAsync(HttpContext context, StatementAccountingAction? action,
        Func<StatementAccountingService, string, string, string, CancellationToken, Task<IResult>> execute)
    {
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        var canManage = EndpointAuthorization.HasAnyPermission(context,
            UserPermission.AdminMaintenance, UserPermission.ManageLedgerReports);
        var controllerRequired = action is StatementAccountingAction.ApproveRule or StatementAccountingAction.RetireRule
            or StatementAccountingAction.ApproveExclusion;
        if (!HasAccountingPackageTenantScope(tenant) || !TryResolveActor(context, out var actor) ||
            (!canManage && (action.HasValue || !EndpointAuthorization.HasPermission(context, UserPermission.ViewLedgerReports))) ||
            controllerRequired && !HasLedgerCertificationPermission(context) && !TryResolveControllerRole(context, out _))
            return EndpointHelpers.Forbidden();
        try
        {
            var service = context.RequestServices.GetService<StatementAccountingService>();
            if (service is null)
                return ServiceUnavailable("Statement accounting requires a durable ledger and retained source evidence.");
            return await execute(service, tenant.TenantId!, tenant.CompanyId!, actor, context.RequestAborted).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            return EndpointHelpers.Forbidden();
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return ApiProblemDetails.Conflict(context, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or System.Data.Common.DbException)
        {
            return Results.Problem("The retained source or ledger evidence is unavailable. Refresh before retrying.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(StatementAccountingWorkspace))]
[JsonSerializable(typeof(StatementAccountingSimulation))]
[JsonSerializable(typeof(StatementAccountingResult))]
internal sealed partial class StatementAccountingJsonContext : JsonSerializerContext;
