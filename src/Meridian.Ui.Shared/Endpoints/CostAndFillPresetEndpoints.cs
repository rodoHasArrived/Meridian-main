using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Host-scoped cost and fill presets. Reading needs strategy access; every change is governed host
/// policy and needs <see cref="UserPermission.ModifyConfig"/>, a reason, and an authenticated actor.
/// </summary>
public static class CostAndFillPresetEndpoints
{
    public static void MapCostAndFillPresetEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("").WithTags("Strategy");
        group.RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies, UserPermission.ModifyConfig);

        group.MapGet(UiApiRoutes.StrategyCostAndFillPresets, async (HttpContext context, CancellationToken ct) =>
        {
            var store = context.RequestServices.GetService<CostAndFillPresetStore>();
            return store is null
                ? Unavailable(jsonOptions)
                : Results.Json(await store.GetCatalogAsync(ct).ConfigureAwait(false), jsonOptions);
        })
        .WithName("GetCostAndFillPresets")
        .WithDescription("Lists the host's named cost and fill presets with their version history and the default preset.")
        .Produces<CostAndFillPresetCatalogDto>(200)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost(UiApiRoutes.StrategyCostAndFillPresets,
            (CreateCostAndFillPresetRequest request, HttpContext context, CancellationToken ct) =>
                ChangeAsync(context, jsonOptions, StatusCodes.Status201Created,
                    (store, actor) => store.CreateAsync(request, actor, ct)))
        .WithName("CreateCostAndFillPreset")
        .WithDescription("Creates a named cost and fill preset at version 1. A reason is required and audited.")
        .RequirePermission(UserPermission.ModifyConfig)
        .Produces<CostAndFillPresetDto>(201);

        group.MapPut(UiApiRoutes.StrategyCostAndFillPresetById,
            (string presetId, UpdateCostAndFillPresetRequest request, HttpContext context, CancellationToken ct) =>
                ChangeAsync(context, jsonOptions, StatusCodes.Status200OK,
                    (store, actor) => store.UpdateAsync(presetId, request, actor, ct)))
        .WithName("UpdateCostAndFillPreset")
        .WithDescription("Adds a new version to a preset. Earlier versions, and runs that used them, are unchanged.")
        .RequirePermission(UserPermission.ModifyConfig)
        .Produces<CostAndFillPresetDto>(200);

        group.MapPut(UiApiRoutes.StrategyCostAndFillPresetDefault,
            (SetDefaultCostAndFillPresetRequest request, HttpContext context, CancellationToken ct) =>
                ChangeAsync(context, jsonOptions, StatusCodes.Status200OK,
                    (store, actor) => store.SetDefaultAsync(request, actor, ct)))
        .WithName("SetDefaultCostAndFillPreset")
        .WithDescription("Makes a preset the default for runs that do not choose one. Affects future runs only.")
        .RequirePermission(UserPermission.ModifyConfig)
        .Produces<CostAndFillPresetDto>(200);
    }

    private static async Task<IResult> ChangeAsync(
        HttpContext context,
        JsonSerializerOptions jsonOptions,
        int successStatus,
        Func<CostAndFillPresetStore, string, Task<CostAndFillPresetDto>> change)
    {
        var store = context.RequestServices.GetService<CostAndFillPresetStore>();
        if (store is null)
            return Unavailable(jsonOptions);
        if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            return Results.Unauthorized();
        try
        {
            return Results.Json(await change(store, actor).ConfigureAwait(false), jsonOptions, statusCode: successStatus);
        }
        catch (CostAndFillPresetException failure)
        {
            var status = failure.Code switch
            {
                "unknown_preset" => StatusCodes.Status404NotFound,
                "stale_version" or "duplicate_name" => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status400BadRequest
            };
            return Results.Json(new { code = failure.Code, error = failure.Message }, jsonOptions, statusCode: status);
        }
    }

    private static IResult Unavailable(JsonSerializerOptions jsonOptions) =>
        Results.Problem("Cost and fill presets are unavailable on this host.", statusCode: StatusCodes.Status503ServiceUnavailable);
}
