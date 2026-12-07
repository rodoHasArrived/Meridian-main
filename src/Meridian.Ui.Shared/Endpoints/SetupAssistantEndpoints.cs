using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services.SetupAssistant;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Maps the Setup Assistant: a read of host-evaluated capability readiness, a recheck that
/// records verified capabilities for drift detection, and personal progress updates. None of
/// these endpoints change host configuration, credentials, databases, or trading authority.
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
    }

    private static string CurrentUser(HttpContext context) =>
        context.Items[LoginSessionMiddleware.CurrentUserKey] as string
        ?? throw new InvalidOperationException("An authenticated user is required.");
}
