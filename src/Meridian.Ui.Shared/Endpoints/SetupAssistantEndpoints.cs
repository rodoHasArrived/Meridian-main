using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Application.Setup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Maps the Setup Assistant: a read of host-evaluated capability readiness, a recheck that
/// records verified capabilities for drift detection, and personal progress updates. Two routes
/// change host configuration after an explicit confirmation: the data directory and the generated
/// price source. None change credentials, databases, order routing, or trading authority.
/// </summary>
public static class SetupAssistantEndpoints
{
    public static void MapSetupAssistantEndpoints(this WebApplication app)
    {
        app.MapGet(UiApiRoutes.SetupAssistant, async (HttpContext context, SetupAssistantService service, CancellationToken ct) =>
                Results.Ok(await service.GetAsync(CurrentUser(context), ct).ConfigureAwait(false)))
            .WithTags("Setup assistant")
            .WithName("GetSetupAssistantPlan")
            .Produces<SetupAssistantPlanDto>(200)
            .RequireAuthenticatedSessionOrScopedLocalOperatorRead();

        // Read-only and light enough for the workstations to call when an operator changes page.
        app.MapGet(UiApiRoutes.SetupAssistantPageReadiness, async (string? page, SetupAssistantService service, CancellationToken ct) =>
                SetupPageCapabilities.NormalizePage(page) is { } path
                    ? Results.Ok(await service.EvaluatePageAsync(path, ct).ConfigureAwait(false))
                    : Results.BadRequest(new { error = "A workstation page path such as /accounting is required." }))
            .WithTags("Setup assistant")
            .WithName("GetSetupAssistantPageReadiness")
            .Produces<SetupPageReadinessDto>(200)
            .Produces(400)
            .RequireAuthenticatedSessionOrScopedLocalOperatorRead();

        // Read-only, but it opens database connections, so the browser calls it only when the
        // operator asks for an assessment rather than on every page load.
        app.MapGet(UiApiRoutes.SetupAssistantUpgradeReadiness, async (SetupUpgradeReadinessService service, CancellationToken ct) =>
                Results.Ok(await service.AssessAsync(ct).ConfigureAwait(false)))
            .WithTags("Setup assistant")
            .WithName("GetSetupAssistantUpgradeReadiness")
            .Produces<SetupUpgradeReadinessDto>(200)
            .RequireAuthenticatedSessionOrScopedLocalOperatorRead();

        app.MapPost(UiApiRoutes.SetupAssistantRecheck, async (HttpContext context, SetupAssistantService service, CancellationToken ct) =>
                Results.Ok(await service.RecheckAsync(CurrentUser(context), ct).ConfigureAwait(false)))
            .WithTags("Setup assistant")
            .WithName("RecheckSetupAssistantPlan")
            .Produces<SetupAssistantPlanDto>(200)
            .RequireAuthenticatedSession();

        app.MapPut(UiApiRoutes.SetupAssistantProgress, async (
                HttpContext context,
                UpdateSetupAssistantProgressRequestDto request,
                SetupAssistantService service,
                CancellationToken ct) =>
            {
                try
                {
                    return Results.Ok(await service.UpdateProgressAsync(CurrentUser(context), request, ct).ConfigureAwait(false));
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            })
            .WithTags("Setup assistant")
            .WithName("UpdateSetupAssistantProgress")
            .Produces<SetupAssistantPlanDto>(200)
            .Produces(400)
            .RequireAuthenticatedSession();

        // Read-only: lists the proposed and current data directories and measures free space.
        // It never creates a directory, moves data, or writes configuration.
        app.MapPost(UiApiRoutes.SetupAssistantDataRootPreview, (SetupDataRootPreviewRequestDto request, SetupDataRootService service) =>
                Results.Ok(service.Preview(request?.ProposedDataRoot)))
            .WithTags("Setup assistant")
            .WithName("PreviewSetupAssistantDataRoot")
            .Produces<SetupDataRootPreviewDto>(200)
            .RequireAuthenticatedSession()
            .RequirePermission(UserPermission.ModifyConfig);

        // It saves DataRoot in the
        // same configuration document as the storage settings, only after the re-evaluated preview
        // allows it and the operator acknowledged its consequences. It moves no data, and the
        // running host keeps its current directory until it restarts.
        app.MapPut(UiApiRoutes.SetupAssistantDataRoot, async (ApplySetupDataRootRequestDto request, SetupDataRootService service, CancellationToken ct) =>
            {
                var result = await service.ApplyAsync(request, ct).ConfigureAwait(false);
                return result.Applied ? Results.Ok(result) : Results.UnprocessableEntity(result);
            })
            .WithTags("Setup assistant")
            .WithName("ApplySetupAssistantDataRoot")
            .Produces<SetupDataRootApplyResultDto>(200)
            .Produces<SetupDataRootApplyResultDto>(422)
            .RequireAuthenticatedSession()
            .RequirePermission(UserPermission.ModifyConfig)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapGet(UiApiRoutes.SetupAssistantGeneratedPrices, (SetupGeneratedPricesService service) => Results.Ok(service.Get()))
            .WithTags("Setup assistant")
            .WithName("GetSetupAssistantGeneratedPrices")
            .Produces<SetupGeneratedPricesDto>(200)
            .RequireAuthenticatedSessionOrScopedLocalOperatorRead();

        // Needs the same permissions as the backfill provider editor, because it writes the same section.
        app.MapPut(UiApiRoutes.SetupAssistantGeneratedPrices, async (UpdateSetupGeneratedPricesRequestDto request, SetupGeneratedPricesService service, CancellationToken ct) =>
            {
                var result = await service.UpdateAsync(request, ct).ConfigureAwait(false);
                return result.Applied ? Results.Ok(result) : Results.UnprocessableEntity(result);
            })
            .WithTags("Setup assistant")
            .WithName("UpdateSetupAssistantGeneratedPrices")
            .Produces<SetupGeneratedPricesResultDto>(200)
            .Produces<SetupGeneratedPricesResultDto>(422)
            .RequireAuthenticatedSession()
            .RequirePermission(UserPermission.ManageProviders)
            .RequirePermission(UserPermission.ModifyConfig)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    private static string CurrentUser(HttpContext context) =>
        context.Items[LoginSessionMiddleware.CurrentUserKey] as string
        ?? throw new InvalidOperationException("An authenticated user is required.");
}
