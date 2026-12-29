using System.Text.Json;
using Meridian.Backtesting.Portfolio.BrokerFees;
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

        group.MapGet(UiApiRoutes.StrategyBrokerFeeSchedules, () => Results.Json(ListBrokerFeeSchedules(), jsonOptions))
        .WithName("GetBrokerFeeSchedules")
        .WithDescription("Lists the broker fee schedules a BrokerSchedule preset can pin, with version, upstream provenance and whether native backtests can apply each one.")
        .Produces<IReadOnlyList<BrokerFeeScheduleSummaryDto>>(200);

        group.MapPost(UiApiRoutes.StrategyCostAndFillPresets,
            (CreateCostAndFillPresetRequest request, HttpContext context, CancellationToken ct) =>
                ChangeAsync(context, jsonOptions, StatusCodes.Status201Created,
                    (store, actor) => store.CreateAsync(request, actor, ct), request?.Settings))
        .WithName("CreateCostAndFillPreset")
        .WithDescription("Creates a named cost and fill preset at version 1. A reason is required and audited.")
        .RequirePermission(UserPermission.ModifyConfig)
        .Produces<CostAndFillPresetDto>(201);

        group.MapPut(UiApiRoutes.StrategyCostAndFillPresetById,
            (string presetId, UpdateCostAndFillPresetRequest request, HttpContext context, CancellationToken ct) =>
                ChangeAsync(context, jsonOptions, StatusCodes.Status200OK,
                    (store, actor) => store.UpdateAsync(presetId, request, actor, ct), request?.Settings))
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
        Func<CostAndFillPresetStore, string, Task<CostAndFillPresetDto>> change,
        CostAndFillSettingsDto? settings = null)
    {
        var store = context.RequestServices.GetService<CostAndFillPresetStore>();
        if (store is null)
            return Unavailable(jsonOptions);
        if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            return Results.Unauthorized();
        if (BrokerFeeScheduleProblem(settings) is { } scheduleProblem)
            return Results.Json(new { code = scheduleProblem.Code, error = scheduleProblem.Error }, jsonOptions, statusCode: StatusCodes.Status400BadRequest);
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

    /// <summary>Every schedule in the host catalog, with its native-backtest readiness and provenance.</summary>
    public static IReadOnlyList<BrokerFeeScheduleSummaryDto> ListBrokerFeeSchedules() =>
        BrokerFeeScheduleCatalog.All
            .Select(static schedule =>
            {
                var refusal = BrokerFeeScheduleSelection.EquityRefusal(schedule);
                return new BrokerFeeScheduleSummaryDto(
                    schedule.Id,
                    schedule.Version,
                    schedule.DisplayName,
                    refusal is null,
                    refusal,
                    schedule.Provenance.UpstreamRepository,
                    schedule.Provenance.UpstreamPath,
                    schedule.Provenance.UpstreamCommit,
                    schedule.Provenance.License,
                    schedule.Provenance.ModifiedByMeridian);
            })
            .ToArray();

    /// <summary>
    /// The store checks the shape of a schedule selection; only the host knows its catalog, so an
    /// unknown schedule, a version this host does not carry, or a schedule native backtests cannot
    /// apply is refused here before a preset version is written.
    /// </summary>
    internal static (string Code, string Error)? BrokerFeeScheduleProblem(CostAndFillSettingsDto? settings)
    {
        if (settings is null || !string.Equals(settings.CommissionKind, "BrokerSchedule", StringComparison.OrdinalIgnoreCase))
            return null;
        if (string.IsNullOrWhiteSpace(settings.CommissionScheduleId))
            return null; // The store reports the missing schedule with the other settings problems.
        var schedule = BrokerFeeScheduleCatalog.All.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, settings.CommissionScheduleId, StringComparison.Ordinal));
        if (schedule is null)
            return ("unknown_fee_schedule", $"Choose a broker fee schedule this host carries; '{settings.CommissionScheduleId}' is not one.");
        if (!string.Equals(schedule.Version, settings.CommissionScheduleVersion, StringComparison.Ordinal))
            return ("fee_schedule_version", $"This host carries '{schedule.Id}' at version '{schedule.Version}', not '{settings.CommissionScheduleVersion}'.");
        return BrokerFeeScheduleSelection.EquityRefusal(schedule) is { } refusal
            ? ("fee_schedule_not_backtestable", $"'{schedule.Id}' cannot be used in a native backtest: {refusal}.")
            : null;
    }

    private static IResult Unavailable(JsonSerializerOptions jsonOptions) =>
        Results.Problem("Cost and fill presets are unavailable on this host.", statusCode: StatusCodes.Status503ServiceUnavailable);
}
