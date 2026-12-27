using System.Text.Json;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class SecurityMasterWorkstationEndpoints
{
    internal static void MapSecurityImportBatchEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup(UiApiRoutes.SecurityMasterImportBatches).WithTags("SecurityMasterImport")
            .RequireWorkstationTenantScope();
        group.MapPost("", async (StartSecurityImportRequest? request, HttpContext context,
            [FromServices] SecurityMasterImportBatchService? service, [FromServices] IFundProfileTenantGuard? guard,
            [FromServices] IFundProfileTenancyRegistry? registry) =>
        {
            if (!TryRepairActor(context, true, out var actor, out var refusal))
                return refusal!;
            if (service is null)
                return WorkbenchServiceUnavailable();
            if (request is null)
                return WorkbenchMissingPayload("A reviewed import file is required.");
            var ct = context.RequestAborted;
            return await ExecuteImportAsync(async () =>
            {
                var scope = await service.GetAccountingScopeAsync(request.SourceWorkflowId, ct);
                var denied = await GuardReviewFundAsync(context, scope.FundProfileId, guard, registry);
                return denied ?? Results.Json(await service.StageAsync(request, scope, actor!, ct), jsonOptions);
            });
        }).WithName("StageSecurityImportBatch").RequirePermission(UserPermission.ModifySecurityMaster)
            .Produces<SecurityImportStageResult>().Produces(400).Produces(401).Produces(403).Produces(404)
            .Produces(409).Produces(422).Produces(501).Produces(503);

        group.MapGet("/{batchId:guid}", async (Guid batchId, HttpContext context,
            [FromServices] SecurityMasterImportBatchService? service, [FromServices] IFundProfileTenantGuard? guard,
            [FromServices] IFundProfileTenancyRegistry? registry) =>
        {
            if (!TryRepairActor(context, false, out var actor, out var refusal))
                return refusal!;
            if (service is null)
                return WorkbenchServiceUnavailable();
            var ct = context.RequestAborted;
            return await ExecuteImportAsync(async () =>
            {
                var fund = await service.GetFundProfileIdAsync(batchId, actor!, ct);
                var denied = await GuardReviewFundAsync(context, fund, guard, registry);
                return denied ?? Results.Json(await service.GetAsync(batchId, actor!, ct), jsonOptions);
            });
        }).WithName("GetSecurityImportBatch").RequirePermission(UserPermission.ViewSecurityMaster)
            .Produces<SecurityImportReview>().Produces(401).Produces(403).Produces(404)
            .Produces(409).Produces(422).Produces(501).Produces(503);

        foreach (var (command, name) in new[]
        {
            ("submit", "SubmitSecurityImportBatch"),
            ("approve", "ApproveSecurityImportBatch"),
            ("publish", "PublishSecurityImportBatch"),
        })
        {
            group.MapPost($"/{{batchId:guid}}/{command}", async (Guid batchId, ReviewSecurityImportRequest? request,
                HttpContext context, [FromServices] SecurityMasterImportBatchService? service,
                [FromServices] IFundProfileTenantGuard? guard, [FromServices] IFundProfileTenancyRegistry? registry) =>
            {
                if (!TryRepairActor(context, true, out var actor, out var refusal))
                    return refusal!;
                if (service is null)
                    return WorkbenchServiceUnavailable();
                if (request is null)
                    return WorkbenchMissingPayload("The current import review is required.");
                var ct = context.RequestAborted;
                return await ExecuteImportAsync(async () =>
                {
                    var fund = await service.GetFundProfileIdAsync(batchId, actor!, ct);
                    var denied = await GuardReviewFundAsync(context, fund, guard, registry);
                    return denied ?? Results.Json(await service.ExecuteAsync(batchId, command, request, actor!, ct), jsonOptions);
                });
            }).WithName(name).RequirePermission(UserPermission.ModifySecurityMaster)
                .Produces<SecurityImportReview>().Produces(400).Produces(401).Produces(403).Produces(404)
                .Produces(409).Produces(422).Produces(501).Produces(503);
        }
    }

    internal static async Task<IResult?> GuardReviewFundAsync(HttpContext context, string fundProfileId,
        IFundProfileTenantGuard? guard, IFundProfileTenancyRegistry? registry)
    {
        if (guard is null || registry is null || string.IsNullOrWhiteSpace(fundProfileId))
            return Results.Problem("Fund ownership must be verified before reviewing changes.", statusCode: 503);
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!tenant.HasTenantScope || !(await guard.EvaluateAsync(tenant, fundProfileId, context.RequestAborted)).IsAllowed)
            return EndpointHelpers.Forbidden();
        try
        {
            // A preview, malformed request or read must never claim ownership of an unbound fund.
            return await SecurityMasterReviewOwnership.AllowsAsync(registry,
                new SecurityMasterImpactScope(tenant.TenantId!, tenant.CompanyId), fundProfileId, context.RequestAborted)
                ? null : EndpointHelpers.Forbidden();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return Results.Problem("The fund ownership registry could not be reached.", statusCode: 503);
        }
    }

    private static async Task<IResult> ExecuteImportAsync(Func<Task<IResult>> operation)
    {
        try
        {
            return await operation();
        }
        catch (UnauthorizedAccessException) { return EndpointHelpers.Forbidden(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (SecurityImportConflictException error) { return Results.Problem(error.Message, statusCode: 409); }
        catch (ArgumentException error) { return Results.Problem(error.Message, statusCode: 422); }
    }
}
