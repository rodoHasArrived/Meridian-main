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
/// User-defined analytical classifications and the exposure they group. Everything needs trade-read
/// permission, because a classification only regroups exposure the caller can already read; a
/// personal classification is changed by its owner, a shared one only with
/// <see cref="UserPermission.ModifyConfig"/>. Grouped exposure is filtered to the caller's account
/// scope exactly as <c>/api/portfolio/exposure</c> is.
/// </summary>
public static class AnalyticalClassificationEndpoints
{
    public static void MapAnalyticalClassificationEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("").WithTags("Portfolio");
        group.RequirePermission(UserPermission.ViewTrades);

        group.MapGet(UiApiRoutes.PortfolioClassifications, (HttpContext context, CancellationToken ct) =>
            RunAsync(context, jsonOptions, StatusCodes.Status200OK,
                (store, actor, canEditShared) => store.GetCatalogAsync(actor, canEditShared, ct)))
        .WithName("GetAnalyticalClassifications")
        .WithDescription("Lists shared classifications and the caller's personal ones, with revision history and the limits the host enforces.")
        .Produces<AnalyticalClassificationCatalogDto>(200);

        group.MapPost(UiApiRoutes.PortfolioClassifications,
            (CreateAnalyticalClassificationRequest request, HttpContext context, CancellationToken ct) =>
                RunAsync(context, jsonOptions, StatusCodes.Status201Created,
                    (store, actor, canEditShared) => store.CreateAsync(request, actor, canEditShared, ct)))
        .WithName("CreateAnalyticalClassification")
        .WithDescription("Creates a personal or shared classification at revision 1. Shared needs ModifyConfig.")
        .Produces<AnalyticalClassificationSchemeDto>(201);

        group.MapPut(UiApiRoutes.PortfolioClassificationById,
            (string schemeId, UpdateAnalyticalClassificationRequest request, HttpContext context, CancellationToken ct) =>
                RunAsync(context, jsonOptions, StatusCodes.Status200OK,
                    (store, actor, canEditShared) => store.UpdateAsync(schemeId, request, actor, canEditShared, ct)))
        .WithName("UpdateAnalyticalClassification")
        .WithDescription("Adds a revision against the expected revision; a concurrent edit is refused with 409.")
        .Produces<AnalyticalClassificationSchemeDto>(200);

        group.MapPost(UiApiRoutes.PortfolioClassificationRestore,
            (string schemeId, RestoreAnalyticalClassificationRequest request, HttpContext context, CancellationToken ct) =>
                RunAsync(context, jsonOptions, StatusCodes.Status200OK,
                    (store, actor, canEditShared) => store.RestoreAsync(schemeId, request, actor, canEditShared, ct)))
        .WithName("RestoreAnalyticalClassification")
        .WithDescription("Copies an earlier revision forward as a new revision. No revision is rewritten.")
        .Produces<AnalyticalClassificationSchemeDto>(200);

        group.MapPost(UiApiRoutes.PortfolioClassificationArchive,
            (string schemeId, ArchiveAnalyticalClassificationRequest request, HttpContext context, CancellationToken ct) =>
                RunAsync(context, jsonOptions, StatusCodes.Status200OK,
                    (store, actor, canEditShared) => store.ArchiveAsync(schemeId, request, actor, canEditShared, ct)))
        .WithName("ArchiveAnalyticalClassification")
        .WithDescription("Hides a classification from the catalog; its revisions are retained.")
        .Produces<AnalyticalClassificationSchemeDto>(200);

        group.MapGet(UiApiRoutes.PortfolioClassifiedExposure, async (string schemeId, HttpContext context, CancellationToken ct) =>
        {
            var aggregator = context.RequestServices.GetService<IAggregatePortfolioService>();
            if (aggregator is null)
                return Results.Problem("Aggregate portfolio service is not available.", statusCode: StatusCodes.Status503ServiceUnavailable);
            return await RunAsync(context, jsonOptions, StatusCodes.Status200OK, async (store, actor, canEditShared) =>
            {
                var scheme = await store.GetAsync(schemeId, actor, canEditShared, ct).ConfigureAwait(false);
                var positions = await WorkstationEndpoints.FilterToAuthorizedAccountsAsync(
                    context, aggregator.GetAggregatedPositions()).ConfigureAwait(false);
                return WorkstationEndpoints.BuildClassifiedExposureReport(positions, scheme, scheme.Current, DateTimeOffset.UtcNow);
            }).ConfigureAwait(false);
        })
        .WithName("GetClassifiedPortfolioExposure")
        .WithDescription("Groups the caller's authorized cross-strategy exposure by a classification's current revision.")
        .Produces<ClassifiedExposureReportDto>(200)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost(UiApiRoutes.PortfolioClassificationPreview,
            async (string schemeId, UpdateAnalyticalClassificationRequest request, HttpContext context, CancellationToken ct) =>
        {
            var aggregator = context.RequestServices.GetService<IAggregatePortfolioService>();
            if (aggregator is null)
                return Results.Problem("Aggregate portfolio service is not available.", statusCode: StatusCodes.Status503ServiceUnavailable);
            return await RunAsync(context, jsonOptions, StatusCodes.Status200OK, async (store, actor, canEditShared) =>
            {
                var scheme = await store.GetAsync(schemeId, actor, canEditShared, ct).ConfigureAwait(false);
                var proposed = AnalyticalClassificationStore.Validate(
                    request.Name, request.Description, request.Buckets, request.Assignments);
                var positions = await WorkstationEndpoints.FilterToAuthorizedAccountsAsync(
                    context, aggregator.GetAggregatedPositions()).ConfigureAwait(false);
                return WorkstationEndpoints.BuildClassificationChangePreview(
                    positions, scheme, proposed, request.ExpectedRevision, DateTimeOffset.UtcNow);
            }).ConfigureAwait(false);
        })
        .WithName("PreviewAnalyticalClassificationChange")
        .WithDescription("Shows how a proposed revision would regroup current exposure. Nothing is saved.")
        .DeclareNonMutating("Computes a before-and-after grouping from a proposed revision without saving it.")
        .Produces<ClassificationChangePreviewDto>(200);
    }

    private static async Task<IResult> RunAsync<T>(
        HttpContext context,
        JsonSerializerOptions jsonOptions,
        int successStatus,
        Func<AnalyticalClassificationStore, string, bool, Task<T>> action)
    {
        var store = context.RequestServices.GetService<AnalyticalClassificationStore>();
        if (store is null)
            return Results.Problem("Analytical classifications are unavailable on this host.", statusCode: StatusCodes.Status503ServiceUnavailable);
        if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            return Results.Unauthorized();
        var canEditShared = EndpointAuthorization.HasPermission(context, UserPermission.ModifyConfig);
        try
        {
            return Results.Json(await action(store, actor, canEditShared).ConfigureAwait(false), jsonOptions, statusCode: successStatus);
        }
        catch (AnalyticalClassificationException failure)
        {
            var status = failure.Code switch
            {
                "unknown_classification" or "unknown_revision" => StatusCodes.Status404NotFound,
                "not_permitted" => StatusCodes.Status403Forbidden,
                "stale_revision" or "duplicate_name" or "unsupported_schema" => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status400BadRequest
            };
            return Results.Json(new { code = failure.Code, error = failure.Message, problems = failure.Problems }, jsonOptions, statusCode: status);
        }
    }
}
