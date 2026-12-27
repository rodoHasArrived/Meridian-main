using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class ReconciliationWorkstationEndpoints
{
    private static void MapStatements(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationStatementRuns), async (
            HttpContext context,
            [FromServices] IReconciliationApiService? service) =>
        {
            if (service is null)
            {
                return Results.Problem("Reconciliation API service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            if (!TryResolveReconciliationBreakQueueScope(context, out var accessScope))
            {
                return EndpointHelpers.Forbidden();
            }

            return Results.Json(
                await service.ListStatementRunsAsync(accessScope, context.RequestAborted).ConfigureAwait(false),
                jsonOptions);
        })
        .WithName("ListStatementRuns").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<IReadOnlyList<StatementRunSummaryDto>>(200)
        .Produces(403)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope();

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationStatementRuns), async (
            StatementRunCreateDto request,
            HttpContext context,
            [FromServices] IReconciliationApiService? service,
            [FromServices] IAccountQueryService? accounts,
            [FromServices] IStatementReconciliationIntakeAuthority? intakeAuthority) =>
            await CreateStatementRunAsync(request, context, jsonOptions, service, accounts, intakeAuthority).ConfigureAwait(false))
        .WithName("CreateStatementRun").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces<StatementRunDto>(201)
        .Produces(401)
        .Produces(403)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationStatementRunById), async (
            string runId,
            HttpContext context,
            [FromServices] IReconciliationApiService? service) =>
        {
            if (service is null)
            {
                return Results.Problem("Reconciliation API service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            if (!TryResolveReconciliationBreakQueueScope(context, out var accessScope))
            {
                return EndpointHelpers.Forbidden();
            }

            var detail = await service
                .GetStatementRunAsync(runId, accessScope, context.RequestAborted)
                .ConfigureAwait(false);
            return detail is null ? Results.NotFound() : Results.Json(detail, jsonOptions);
        })
        .WithName("GetStatementRun").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<StatementRunDto>(200)
        .Produces(403)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationStatementRunValidation), async (
            string runId,
            HttpContext context,
            [FromServices] IReconciliationApiService? service) =>
        {
            if (service is null)
            {
                return Results.Problem("Reconciliation API service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            if (!TryResolveReconciliationBreakQueueScope(context, out var accessScope))
            {
                return EndpointHelpers.Forbidden();
            }

            var validation = await service
                .GetStatementRunValidationAsync(runId, accessScope, context.RequestAborted)
                .ConfigureAwait(false);
            return validation is null ? Results.NotFound() : Results.Json(validation, jsonOptions);
        })
        .WithName("GetStatementRunValidation").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<StatementRunValidationDto>(200)
        .Produces(403)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationStatementRunBreaks), async (
            string runId,
            HttpContext context,
            [FromServices] IReconciliationApiService? service) =>
        {
            if (service is null)
            {
                return Results.Problem("Reconciliation API service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            if (!TryResolveReconciliationBreakQueueScope(context, out var accessScope))
            {
                return EndpointHelpers.Forbidden();
            }

            var breaks = await service
                .ListStatementRunBreaksAsync(runId, accessScope, context.RequestAborted)
                .ConfigureAwait(false);
            return breaks is null ? Results.NotFound() : Results.Json(breaks, jsonOptions);
        })
        .WithName("ListStatementRunBreaks").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<IReadOnlyList<StatementRunBreakDto>>(200)
        .Produces(403)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope();

        MapStatementManualMatchEndpoints(group, jsonOptions);

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationStatementRunReconcile), async (
            string runId,
            StatementRunReconcileRequestDto request,
            HttpContext context,
            [FromServices] IReconciliationApiService? service) =>
        {
            if (!HasReconciliationMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            if (service is null)
            {
                return Results.Problem("Reconciliation API service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            if (!TryResolveCurrentUser(context, out var currentUser))
            {
                return Results.Unauthorized();
            }

            if (!TryResolveReconciliationBreakQueueScope(context, out var accessScope))
            {
                return EndpointHelpers.Forbidden();
            }

            var trustedRequest = request with { Actor = currentUser };
            var detail = await service
                .ReconcileStatementRunAsync(runId, trustedRequest, accessScope, context.RequestAborted)
                .ConfigureAwait(false);
            if (detail is null)
                return Results.NotFound();
            if (detail.MatchingPreview is null)
                return Results.Problem("Re-running matching requires a completed run, verified canonical rows and current ledger observations.",
                    statusCode: StatusCodes.Status409Conflict);
            return Results.Json(detail, jsonOptions);
        })
        .Produces(409)
        .WithName("ReconcileStatementRun").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces<StatementRunDto>(200)
        .Produces(401)
        .Produces(403)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationStatementExceptions), async (HttpContext context,
            [FromServices] IReconciliationApiService? service) =>
        {
            if (service is null)
            {
                return Results.Problem("Reconciliation API service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            if (!TryResolveReconciliationBreakQueueScope(context, out var accessScope))
            {
                return EndpointHelpers.Forbidden();
            }

            var exceptions = await service
                .ListOpenExceptionsAsync(accessScope, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(exceptions, jsonOptions);
        })
        .WithName("ListStatementExceptions").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<IReadOnlyList<StatementRunExceptionDto>>(200)
        .Produces(403)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope();
        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationStatementBreaks), async (HttpContext context,
            [FromServices] IReconciliationApiService? service) =>
        {
            if (service is null)
            {
                return Results.Problem("Reconciliation API service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            if (!TryResolveReconciliationBreakQueueScope(context, out var accessScope))
            {
                return EndpointHelpers.Forbidden();
            }

            var breaks = await service
                .ListOpenStatementBreaksAsync(accessScope, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(breaks, jsonOptions);
        })
        .WithName("ListOpenStatementBreaks").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<IReadOnlyList<StatementBreakDto>>(200)
        .Produces(403)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationOpenCases), async (HttpContext context,
            [FromServices] IReconciliationApiService? service) =>
        {
            if (service is null)
            {
                return Results.Problem("Reconciliation API service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            if (!TryResolveReconciliationBreakQueueScope(context, out var accessScope))
            {
                return EndpointHelpers.Forbidden();
            }

            var cases = await service
                .ListOpenCasesAsync(accessScope, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(cases, jsonOptions);
        })
        .WithName("ListOpenReconciliationCases").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<IReadOnlyList<ReconciliationCaseSummaryDto>>(200)
        .Produces(403)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationQueueStatus), async (HttpContext context,
            [FromServices] IReconciliationApiService? service) =>
        {
            if (service is null)
            {
                return Results.Problem("Reconciliation API service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            if (!TryResolveReconciliationBreakQueueScope(context, out var accessScope))
            {
                return EndpointHelpers.Forbidden();
            }

            var queueStatus = await service
                .ListQueueStatusAsync(accessScope, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(queueStatus, jsonOptions);
        })
        .WithName("ListReconciliationQueueStatus").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<IReadOnlyList<ReconciliationQueueAccountStatusDto>>(200)
        .Produces(403)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope();
    }
}
