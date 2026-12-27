using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Host-scoped statement reconciliation tolerance profiles. Anyone who can read statement runs can read
/// profiles, so a run's recorded profile version is explainable. Previewing and changing a profile is
/// governed host policy: it needs <see cref="UserPermission.ModifyConfig"/>, a reason and an
/// authenticated actor, and a loosening must be confirmed explicitly. A confirmed loosening waits as a
/// pending revision until a second person approves it (reconciliation-007).
/// </summary>
public static class StatementToleranceProfileEndpoints
{
    public static void MapStatementToleranceProfileEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("").WithTags("Reconciliation");
        group.RequireAnyPermission(
            UserPermission.ViewDirectLending,
            UserPermission.ViewSecurityMaster,
            UserPermission.ManageDirectLending,
            UserPermission.ModifySecurityMaster,
            UserPermission.AdminMaintenance,
            UserPermission.ModifyConfig);

        group.MapGet(UiApiRoutes.ReconciliationToleranceProfiles, (HttpContext context, CancellationToken ct) =>
                ReadAsync(context, jsonOptions, async store => Results.Json(await store.GetCatalogAsync(ct).ConfigureAwait(false), jsonOptions)))
            .WithName("GetStatementToleranceProfiles")
            .WithDescription("Lists the host's statement tolerance profiles with version history and compatibility notes from older configuration.")
            .Produces<StatementToleranceProfileCatalogDto>(200)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapGet(UiApiRoutes.ReconciliationToleranceProfileVersion, (string profileId, int version, HttpContext context, CancellationToken ct) =>
                ReadAsync(context, jsonOptions, async store =>
                {
                    var found = await store.GetVersionAsync(profileId, version, ct).ConfigureAwait(false);
                    return found is null
                        ? Results.Json(new { code = "unknown_version", error = $"Version {version} of '{profileId}' is not kept on this host." }, jsonOptions, statusCode: StatusCodes.Status404NotFound)
                        : Results.Json(found, jsonOptions);
                }))
            .WithName("GetStatementToleranceProfileVersion")
            .WithDescription("Returns the exact thresholds of one profile version, as recorded by a statement run.")
            .Produces<StatementToleranceProfileVersionDto>(200)
            .Produces(404);

        group.MapPost(UiApiRoutes.ReconciliationToleranceProfiles,
                (CreateStatementToleranceProfileRequest request, HttpContext context, CancellationToken ct) =>
                    ChangeAsync(context, jsonOptions, StatusCodes.Status201Created, (store, actor) => store.CreateAsync(request, actor, ct)))
            .WithName("CreateStatementToleranceProfile")
            .WithDescription("Creates a tolerance profile at version 1. A reason is required and audited.")
            .RequirePermission(UserPermission.ModifyConfig)
            .Produces<StatementToleranceProfileDto>(201);

        group.MapPut(UiApiRoutes.ReconciliationToleranceProfileById,
                (string profileId, ReviseStatementToleranceProfileRequest request, HttpContext context, CancellationToken ct) =>
                    ChangeAsync(context, jsonOptions, StatusCodes.Status200OK, (store, actor) => store.ReviseAsync(profileId, request, actor, ct)))
            .WithName("ReviseStatementToleranceProfile")
            .WithDescription("Adds a version to a tolerance profile, or holds a loosening for a second person's approval. Earlier versions, and runs that recorded them, are unchanged.")
            .RequirePermission(UserPermission.ModifyConfig)
            .Produces<StatementToleranceProfileDto>(200);

        group.MapPost(UiApiRoutes.ReconciliationToleranceProfileApprove,
                (string profileId, ApproveStatementToleranceRevisionRequest request, HttpContext context, CancellationToken ct) =>
                    ChangeAsync(context, jsonOptions, StatusCodes.Status200OK, (store, actor) => store.ApproveAsync(profileId, request, actor, ct)))
            .WithName("ApproveStatementToleranceRevision")
            .WithDescription("Approves a pending loosening as the next version. Its maker cannot approve it, and it applies only to statement periods ending on or after its effective date.")
            .RequirePermission(UserPermission.ModifyConfig)
            .Produces<StatementToleranceProfileDto>(200);

        group.MapPost(UiApiRoutes.ReconciliationToleranceProfileWithdraw,
                (string profileId, WithdrawStatementToleranceRevisionRequest request, HttpContext context, CancellationToken ct) =>
                    ChangeAsync(context, jsonOptions, StatusCodes.Status200OK, (store, actor) => store.WithdrawAsync(profileId, request, actor, ct)))
            .WithName("WithdrawStatementToleranceRevision")
            .WithDescription("Discards a pending loosening without saving it. A reason is required and audited.")
            .RequirePermission(UserPermission.ModifyConfig)
            .Produces<StatementToleranceProfileDto>(200);

        group.MapPost(UiApiRoutes.ReconciliationToleranceProfilePreview,
                (string profileId, PreviewStatementToleranceProfileRequest request, HttpContext context, CancellationToken ct) =>
                    ReadAsync(context, jsonOptions, async store =>
                    {
                        var schedules = context.RequestServices.GetService<IStatementFetchScheduleStore>() is { } scheduleStore
                            ? (await scheduleStore.ListAsync(ct).ConfigureAwait(false))
                                .Select(static schedule => new StatementToleranceProfileUsage(schedule.ScheduleId, schedule.ToleranceProfileId, schedule.Enabled))
                                .ToArray()
                            : [];
                        var imports = context.RequestServices.GetService<IStatementRunWorkflowService>() is { } workflow
                            ? (await workflow.ListImportsAsync(ct).ConfigureAwait(false)).Select(static item => (string?)item.ToleranceProfileId).ToArray()
                            : [];
                        var preview = await store.PreviewAsync(profileId, request?.Rules, schedules, imports, ct).ConfigureAwait(false);
                        return Results.Json(preview, jsonOptions);
                    }))
            .WithName("PreviewStatementToleranceProfile")
            .WithDescription("Shows what saving proposed thresholds would change and reach, without saving.")
            .RequirePermission(UserPermission.ModifyConfig)
            .Produces<StatementToleranceImpactPreviewDto>(200);
    }

    private static async Task<IResult> ReadAsync(
        HttpContext context, JsonSerializerOptions jsonOptions, Func<StatementToleranceProfileStore, Task<IResult>> read)
    {
        var store = context.RequestServices.GetService<StatementToleranceProfileStore>();
        if (store is null)
            return Unavailable();
        try
        {
            return await read(store).ConfigureAwait(false);
        }
        catch (StatementToleranceProfileException failure)
        {
            return Refused(failure, jsonOptions);
        }
    }

    private static async Task<IResult> ChangeAsync(
        HttpContext context,
        JsonSerializerOptions jsonOptions,
        int successStatus,
        Func<StatementToleranceProfileStore, string, Task<StatementToleranceProfileDto>> change)
    {
        var store = context.RequestServices.GetService<StatementToleranceProfileStore>();
        if (store is null)
            return Unavailable();
        if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            return Results.Unauthorized();
        try
        {
            return Results.Json(await change(store, actor).ConfigureAwait(false), jsonOptions, statusCode: successStatus);
        }
        catch (StatementToleranceProfileException failure)
        {
            return Refused(failure, jsonOptions);
        }
    }

    private static IResult Refused(StatementToleranceProfileException failure, JsonSerializerOptions jsonOptions)
    {
        var status = failure.Code switch
        {
            "unknown_profile" => StatusCodes.Status404NotFound,
            "stale_version" or "duplicate_profile" or "unsupported_schema" or "store_unreadable"
                or "pending_revision_exists" or "stale_pending_revision" => StatusCodes.Status409Conflict,
            "self_approval" => StatusCodes.Status403Forbidden,
            "no_pending_revision" => StatusCodes.Status404NotFound,
            _ => StatusCodes.Status400BadRequest
        };
        return Results.Json(new { code = failure.Code, error = failure.Message }, jsonOptions, statusCode: status);
    }

    private static IResult Unavailable() =>
        Results.Problem("Statement tolerance profiles are unavailable on this host.", statusCode: StatusCodes.Status503ServiceUnavailable);
}
