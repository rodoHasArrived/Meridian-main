using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Risk.Scenarios;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class ReconciliationWorkstationEndpoints
{
    /// <summary>
    /// Hypothetical stress runs over retained brokerage account evidence, scoped exactly as the
    /// margin control read is. Running and retaining a run changes no financial state, so the
    /// routes take the same read permissions as the Margin Control Center.
    /// </summary>
    private static void MapMarginStressEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationMarginStressCompare), async (
            MarginStressRunComparisonRequestDto request,
            HttpContext context,
            [FromServices] MarginStressScenarioService? stress) =>
        {
            if (stress is null)
                return StatementConnectorsNotRegistered();
            var visibleAccounts = await ResolveTenantMarginAccountIdsAsync(context).ConfigureAwait(false);
            if (visibleAccounts is null)
                return EndpointHelpers.Forbidden();

            try
            {
                var result = await stress.CompareAsync(request,
                    owner => IsMarginEvidenceVisible(visibleAccounts, new MarginEvidenceOwner(owner.FundAccountId, owner.ProviderId, owner.AccountId)),
                    context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (InvalidDataException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["comparison"] = [ex.Message] });
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { error = "A selected stress run is not retained or not visible." });
            }
        })
        .WithName("CompareMarginStressRuns").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<MarginStressRunComparisonDto>(200)
        .ProducesValidationProblem()
        .Produces(403)
        .Produces(404)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .RequireWorkstationTenantCompanyScope();

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationMarginStressRuns), async (
            MarginStressRunRequestDto request,
            HttpContext context,
            [FromServices] MarginStressScenarioService? stress) =>
        {
            if (stress is null)
                return StatementConnectorsNotRegistered();
            var visibleAccounts = await ResolveTenantMarginAccountIdsAsync(context).ConfigureAwait(false);
            if (visibleAccounts is null)
                return EndpointHelpers.Forbidden();

            try
            {
                var result = await stress.RunAsync(
                    request,
                    ResolveCurrentActor(context),
                    owner => IsMarginEvidenceVisible(visibleAccounts, new MarginEvidenceOwner(owner.FundAccountId, owner.ProviderId, owner.AccountId)),
                    context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (InvalidDataException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["scenarios"] = [ex.Message] });
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
        })
        .WithName("RunMarginStressScenarios").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<MarginStressRunDto>(200)
        .ProducesValidationProblem()
        .Produces(403)
        .Produces(404)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationMarginStressRuns), async (
            HttpContext context,
            [FromServices] MarginStressScenarioService? stress) =>
        {
            if (stress is null)
                return StatementConnectorsNotRegistered();
            var visibleAccounts = await ResolveTenantMarginAccountIdsAsync(context).ConfigureAwait(false);
            if (visibleAccounts is null)
                return EndpointHelpers.Forbidden();

            var result = await stress.ListAsync(
                owner => IsMarginEvidenceVisible(visibleAccounts, new MarginEvidenceOwner(owner.FundAccountId, owner.ProviderId, owner.AccountId)),
                context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("ListMarginStressRuns").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<IReadOnlyList<MarginStressRunSummaryDto>>(200)
        .Produces(403)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationMarginStressRunById), async (
            string runId,
            HttpContext context,
            [FromServices] MarginStressScenarioService? stress) =>
        {
            if (stress is null)
                return StatementConnectorsNotRegistered();
            var visibleAccounts = await ResolveTenantMarginAccountIdsAsync(context).ConfigureAwait(false);
            if (visibleAccounts is null)
                return EndpointHelpers.Forbidden();

            try
            {
                var result = await stress.GetAsync(
                    runId,
                    owner => IsMarginEvidenceVisible(visibleAccounts, new MarginEvidenceOwner(owner.FundAccountId, owner.ProviderId, owner.AccountId)),
                    context.RequestAborted).ConfigureAwait(false);
                return result is null
                    ? Results.NotFound(new { error = "The stress run is not retained or not visible." })
                    : Results.Json(result, jsonOptions);
            }
            catch (InvalidDataException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status500InternalServerError);
            }
        })
        .WithName("GetMarginStressRun").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<MarginStressRunDto>(200)
        .Produces(403)
        .Produces(404)
        .RequireWorkstationTenantCompanyScope();

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationMarginStressRunVerify), async (
            string runId,
            HttpContext context,
            [FromServices] MarginStressScenarioService? stress) =>
        {
            if (stress is null)
                return StatementConnectorsNotRegistered();
            var visibleAccounts = await ResolveTenantMarginAccountIdsAsync(context).ConfigureAwait(false);
            if (visibleAccounts is null)
                return EndpointHelpers.Forbidden();

            try
            {
                var result = await stress.VerifyAsync(
                    runId,
                    owner => IsMarginEvidenceVisible(visibleAccounts, new MarginEvidenceOwner(owner.FundAccountId, owner.ProviderId, owner.AccountId)),
                    context.RequestAborted).ConfigureAwait(false);
                return result is null
                    ? Results.NotFound(new { error = "The stress run is not retained or not visible." })
                    : Results.Json(result, jsonOptions);
            }
            catch (InvalidDataException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status500InternalServerError);
            }
        })
        .WithName("VerifyMarginStressRun").RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
        .Produces<MarginStressRunVerificationDto>(200)
        .Produces(403)
        .Produces(404)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .RequireWorkstationTenantCompanyScope();
    }
}
