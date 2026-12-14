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
/// Saved portfolio watch conditions. Every route needs trade-read permission; personal conditions belong
/// to their owner and shared ones change only with <see cref="UserPermission.ModifyConfig"/>. Preview and
/// evaluation measure the caller's own authorized exposure — the same fund-scoped contributions and
/// cost-basis valuation as <see cref="UiApiRoutes.PortfolioExposure"/> — and a condition can only flag
/// for investigation; it never reaches orders or governed risk limits.
/// </summary>
public static class PortfolioWatchConditionEndpoints
{
    /// <summary>What a preview or evaluation cannot establish, returned with every result.</summary>
    public static IReadOnlyList<string> Limitations { get; } =
    [
        "Exposure is valued at cost basis, the same basis as the portfolio exposure report; it is not a mark-to-market value.",
        "Only accounts you are authorized to read are measured. Another reader evaluating a shared condition may see a different value.",
        "A watch condition flags for investigation only. It does not block, size or submit orders and does not change any governed risk limit.",
        "Conditions are evaluated when you ask; nothing evaluates them in the background, so a breach between checks is not recorded."
    ];

    public static void MapPortfolioWatchConditionEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("").WithTags("Portfolio");
        group.RequirePermission(UserPermission.ViewTrades);

        group.MapGet(UiApiRoutes.PortfolioWatchConditions, (HttpContext context, bool? includeArchived, CancellationToken ct) =>
            RunAsync(context, jsonOptions, StatusCodes.Status200OK,
                (store, actor, _) => store.GetCatalogAsync(actor, includeArchived ?? false, ct)))
        .WithName("GetPortfolioWatchConditions")
        .WithDescription("Lists the metrics a watch condition can measure, the shared conditions and the caller's personal ones, with revision history and the caller's last evaluation.")
        .Produces<PortfolioWatchConditionCatalogDto>(200)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost(UiApiRoutes.PortfolioWatchConditions,
            (CreatePortfolioWatchConditionRequest request, HttpContext context, CancellationToken ct) =>
                RunAsync(context, jsonOptions, StatusCodes.Status201Created,
                    (store, actor, canEditShared) => store.CreateAsync(request, actor, canEditShared, ct)))
        .WithName("CreatePortfolioWatchCondition")
        .WithDescription("Saves a personal or shared watch condition at revision 1. Shared conditions need config authority.")
        .Produces<PortfolioWatchConditionDto>(201);

        group.MapPut(UiApiRoutes.PortfolioWatchConditionById,
            (string conditionId, RevisePortfolioWatchConditionRequest request, HttpContext context, CancellationToken ct) =>
                RunAsync(context, jsonOptions, StatusCodes.Status200OK,
                    (store, actor, canEditShared) => store.ReviseAsync(conditionId, request, actor, canEditShared, ct)))
        .WithName("RevisePortfolioWatchCondition")
        .WithDescription("Adds a revision. Earlier revisions, and evaluations that used them, are unchanged.")
        .Produces<PortfolioWatchConditionDto>(200);

        group.MapPost(UiApiRoutes.PortfolioWatchConditionRestore,
            (string conditionId, RestorePortfolioWatchConditionRequest request, HttpContext context, CancellationToken ct) =>
                RunAsync(context, jsonOptions, StatusCodes.Status200OK,
                    (store, actor, canEditShared) => store.RestoreAsync(conditionId, request, actor, canEditShared, ct)))
        .WithName("RestorePortfolioWatchCondition")
        .WithDescription("Copies an earlier revision forward as a new revision. Restoring evaluates nothing.")
        .Produces<PortfolioWatchConditionDto>(200);

        group.MapPost(UiApiRoutes.PortfolioWatchConditionArchive,
            (string conditionId, ArchivePortfolioWatchConditionRequest request, HttpContext context, CancellationToken ct) =>
                RunAsync(context, jsonOptions, StatusCodes.Status200OK,
                    (store, actor, canEditShared) => store.ArchiveAsync(conditionId, request, actor, canEditShared, ct)))
        .WithName("ArchivePortfolioWatchCondition")
        .WithDescription("Stops evaluating a condition. Its revisions and retained evaluations are kept.")
        .Produces<PortfolioWatchConditionDto>(200);

        group.MapPost(UiApiRoutes.PortfolioWatchConditionPreview,
            async (PreviewPortfolioWatchConditionRequest request, HttpContext context) =>
            {
                var snapshot = await BuildSnapshotAsync(context).ConfigureAwait(false);
                if (snapshot is null)
                    return AggregatorUnavailable();
                return await RunAsync(context, jsonOptions, StatusCodes.Status200OK, (_, _, _) =>
                {
                    var definition = PortfolioWatchConditionEvaluator.Normalize(request?.Definition);
                    var measurement = PortfolioWatchConditionEvaluator.Measure(definition, snapshot);
                    return Task.FromResult(new PortfolioWatchConditionPreviewDto(
                        definition,
                        PortfolioWatchConditionEvaluator.FindMetric(definition.Metric)!.Unit,
                        measurement.State,
                        measurement.ObservedValue,
                        measurement.Explanation,
                        snapshot.AsOf,
                        Limitations));
                }).ConfigureAwait(false);
            })
        .WithName("PreviewPortfolioWatchCondition")
        .WithDescription("Measures a draft condition against the caller's current authorized exposure. Saves nothing and retains no evaluation.")
        .Produces<PortfolioWatchConditionPreviewDto>(200)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost(UiApiRoutes.PortfolioWatchConditionEvaluate, async (HttpContext context, CancellationToken ct) =>
        {
            var snapshot = await BuildSnapshotAsync(context).ConfigureAwait(false);
            if (snapshot is null)
                return AggregatorUnavailable();
            return await RunAsync(context, jsonOptions, StatusCodes.Status200OK, async (store, actor, _) =>
                new PortfolioWatchEvaluationRunDto(
                    snapshot.AsOf,
                    await store.EvaluateAsync(actor, snapshot, ct).ConfigureAwait(false),
                    Limitations)).ConfigureAwait(false);
        })
        .WithName("EvaluatePortfolioWatchConditions")
        .WithDescription("Measures every active condition the caller can see against their current authorized exposure and retains one evaluation each, flagging any that breach.")
        .Produces<PortfolioWatchEvaluationRunDto>(200)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>
    /// The caller's authorized exposure, built with the exposure report's own scoping and valuation so
    /// a condition measures the figure the operator reads. Null when no aggregation service is composed.
    /// </summary>
    internal static async Task<PortfolioWatchSnapshot?> BuildSnapshotAsync(HttpContext context)
    {
        var aggregator = context.RequestServices.GetService<IAggregatePortfolioService>();
        if (aggregator is null)
            return null;
        var scoped = await WorkstationEndpoints.FilterToAuthorizedAccountsAsync(context, aggregator.GetAggregatedPositions()).ConfigureAwait(false);
        var report = WorkstationEndpoints.BuildExposureReport(scoped);
        return new PortfolioWatchSnapshot(
            report.GrossExposure,
            report.NetExposure,
            WorkstationEndpoints.SymbolGrossExposure(scoped),
            scoped.Sum(static position => position.TotalUnrealisedPnl),
            scoped.Count(static position => position.TotalQuantity != 0m),
            report.AsOf);
    }

    private static async Task<IResult> RunAsync<T>(
        HttpContext context,
        JsonSerializerOptions jsonOptions,
        int successStatus,
        Func<PortfolioWatchConditionStore, string, bool, Task<T>> action)
    {
        var store = context.RequestServices.GetService<PortfolioWatchConditionStore>();
        if (store is null)
            return Results.Problem("Portfolio watch conditions are unavailable on this host.", statusCode: StatusCodes.Status503ServiceUnavailable);
        if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            return Results.Unauthorized();
        var canEditShared = EndpointAuthorization.HasPermission(context, UserPermission.ModifyConfig);
        try
        {
            return Results.Json(await action(store, actor, canEditShared).ConfigureAwait(false), jsonOptions, statusCode: successStatus);
        }
        catch (PortfolioWatchConditionException failure)
        {
            var status = failure.Code switch
            {
                "unknown_condition" or "unknown_revision" => StatusCodes.Status404NotFound,
                "not_permitted" or "action_not_permitted" => StatusCodes.Status403Forbidden,
                "stale_revision" or "duplicate_name" or "unsupported_schema" or "archived" => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status400BadRequest
            };
            return Results.Json(new { code = failure.Code, error = failure.Message, problems = failure.Problems }, jsonOptions, statusCode: status);
        }
    }

    private static IResult AggregatorUnavailable() =>
        Results.Problem("Aggregate portfolio service is not available.", statusCode: StatusCodes.Status503ServiceUnavailable);
}
