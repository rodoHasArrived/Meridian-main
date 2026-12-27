using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// The signed-in operator's investigations: a question, the pages gathered to answer it, and notes.
/// They are personal working state. Only their owner can read or change them, nothing here changes a
/// record, and the change check reads each record under the same permission and scope rules as the
/// record's own page. For a page it reports only whether the record's version and state moved; for a
/// kept figure it reports the amount then and now.
/// </summary>
public static partial class WorkstationEndpoints
{
    private const int MaxInvestigationFreshnessChecks = FileInvestigationStore.MaxPagesPerInvestigation;

    private static void MapInvestigationEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationInvestigations), async (HttpContext context) =>
        {
            if (!TryResolveInvestigationStore(context, out var store, out var operatorKey, out var refusal))
                return refusal;

            return Results.Json(await store.ListAsync(operatorKey, context.RequestAborted).ConfigureAwait(false), jsonOptions);
        })
        .WithName("GetWorkstationInvestigations").RequireAuthenticatedSession()
        .Produces<IReadOnlyList<InvestigationDto>>(200)
        .Produces(401)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationInvestigations), async (InvestigationCreateRequest request, HttpContext context) =>
        {
            if (!TryResolveInvestigationStore(context, out var store, out var operatorKey, out var refusal))
                return refusal;

            return await RunInvestigationCommandAsync(async () =>
            {
                var firstPage = request?.FirstPage is { } input
                    ? await CapturePageAsync(context, input.Route, input.Label).ConfigureAwait(false)
                    : null;
                var created = await store.CreateAsync(operatorKey, request?.Question ?? string.Empty, firstPage, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(created, jsonOptions, statusCode: StatusCodes.Status201Created);
            }, jsonOptions).ConfigureAwait(false);
        })
        .WithName("CreateWorkstationInvestigation").RequireAuthenticatedSession()
        .Produces<InvestigationDto>(201)
        .Produces<InvestigationProblemDto>(400)
        .Produces(401)
        .Produces<InvestigationProblemDto>(409)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationInvestigationById), async (string investigationId, HttpContext context) =>
        {
            if (!TryResolveInvestigationStore(context, out var store, out var operatorKey, out var refusal))
                return refusal;

            var investigation = await store.GetAsync(operatorKey, investigationId, context.RequestAborted).ConfigureAwait(false);
            return investigation is null ? InvestigationNotFound(jsonOptions) : Results.Json(investigation, jsonOptions);
        })
        .WithName("GetWorkstationInvestigation").RequireAuthenticatedSession()
        .Produces<InvestigationDto>(200)
        .Produces(401)
        .Produces<InvestigationProblemDto>(404)
        .Produces(501);

        group.MapPut(WorkstationSubroute(UiApiRoutes.WorkstationInvestigationById), async (string investigationId, InvestigationUpdateRequest request, HttpContext context) =>
        {
            if (!TryResolveInvestigationStore(context, out var store, out var operatorKey, out var refusal))
                return refusal;

            return await RunInvestigationCommandAsync(async () => Results.Json(
                await store.UpdateAsync(operatorKey, investigationId, request, context.RequestAborted).ConfigureAwait(false), jsonOptions),
                jsonOptions).ConfigureAwait(false);
        })
        .WithName("UpdateWorkstationInvestigation").RequireAuthenticatedSession()
        .Produces<InvestigationDto>(200)
        .Produces<InvestigationProblemDto>(400)
        .Produces(401)
        .Produces<InvestigationProblemDto>(404)
        .Produces<InvestigationProblemDto>(409)
        .Produces(501);

        group.MapDelete(WorkstationSubroute(UiApiRoutes.WorkstationInvestigationById), async (string investigationId, long? expectedRevision, HttpContext context) =>
        {
            if (!TryResolveInvestigationStore(context, out var store, out var operatorKey, out var refusal))
                return refusal;
            if (expectedRevision is not { } revision)
                return RevisionRequired(jsonOptions);

            return await RunInvestigationCommandAsync(async () =>
            {
                await store.DeleteAsync(operatorKey, investigationId, revision, context.RequestAborted).ConfigureAwait(false);
                return Results.NoContent();
            }, jsonOptions).ConfigureAwait(false);
        })
        .WithName("DeleteWorkstationInvestigation").RequireAuthenticatedSession()
        .Produces(204)
        .Produces<InvestigationProblemDto>(400)
        .Produces(401)
        .Produces<InvestigationProblemDto>(404)
        .Produces<InvestigationProblemDto>(409)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationInvestigationPages), async (string investigationId, InvestigationPageAddRequest request, HttpContext context) =>
        {
            if (!TryResolveInvestigationStore(context, out var store, out var operatorKey, out var refusal))
                return refusal;

            return await RunInvestigationCommandAsync(async () =>
            {
                var page = await CapturePageAsync(context, request.Route, request.Label).ConfigureAwait(false);
                return Results.Json(await store.AddPageAsync(operatorKey, investigationId, request.ExpectedRevision, page, context.RequestAborted)
                    .ConfigureAwait(false), jsonOptions);
            }, jsonOptions).ConfigureAwait(false);
        })
        .WithName("AddWorkstationInvestigationPage").RequireAuthenticatedSession()
        .Produces<InvestigationDto>(200)
        .Produces<InvestigationProblemDto>(400)
        .Produces(401)
        .Produces<InvestigationProblemDto>(404)
        .Produces<InvestigationProblemDto>(409)
        .Produces(501);

        group.MapDelete(WorkstationSubroute(UiApiRoutes.WorkstationInvestigationPages), async (string investigationId, string? route, long? expectedRevision, HttpContext context) =>
        {
            if (!TryResolveInvestigationStore(context, out var store, out var operatorKey, out var refusal))
                return refusal;
            if (expectedRevision is not { } revision)
                return RevisionRequired(jsonOptions);
            if (string.IsNullOrWhiteSpace(route))
            {
                return Results.Json(new InvestigationProblemDto("invalid_page", "Name the page route to remove."),
                    jsonOptions, statusCode: StatusCodes.Status400BadRequest);
            }

            return await RunInvestigationCommandAsync(async () => Results.Json(
                await store.RemovePageAsync(operatorKey, investigationId, revision, route, context.RequestAborted).ConfigureAwait(false), jsonOptions),
                jsonOptions).ConfigureAwait(false);
        })
        .WithName("RemoveWorkstationInvestigationPage").RequireAuthenticatedSession()
        .Produces<InvestigationDto>(200)
        .Produces<InvestigationProblemDto>(400)
        .Produces(401)
        .Produces<InvestigationProblemDto>(404)
        .Produces<InvestigationProblemDto>(409)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationInvestigationFigures), async (string investigationId, InvestigationFigureAddRequest request, HttpContext context) =>
        {
            if (!TryResolveInvestigationStore(context, out var store, out var operatorKey, out var refusal))
                return refusal;

            return await RunInvestigationCommandAsync(async () =>
            {
                var figure = await InvestigationFigures.CaptureAsync(context, request?.Source, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(await store.AddFigureAsync(operatorKey, investigationId, request!.ExpectedRevision, figure, context.RequestAborted)
                    .ConfigureAwait(false), jsonOptions);
            }, jsonOptions).ConfigureAwait(false);
        })
        .WithName("AddWorkstationInvestigationFigure").RequireAuthenticatedSession()
        .Produces<InvestigationDto>(200)
        .Produces<InvestigationProblemDto>(400)
        .Produces(401)
        .Produces<InvestigationProblemDto>(404)
        .Produces<InvestigationProblemDto>(409)
        .Produces(501);

        group.MapDelete(WorkstationSubroute(UiApiRoutes.WorkstationInvestigationFigures), async (string investigationId, string? figureId, long? expectedRevision, HttpContext context) =>
        {
            if (!TryResolveInvestigationStore(context, out var store, out var operatorKey, out var refusal))
                return refusal;
            if (expectedRevision is not { } revision)
                return RevisionRequired(jsonOptions);
            if (string.IsNullOrWhiteSpace(figureId))
            {
                return Results.Json(new InvestigationProblemDto("invalid_figure", "Name the figure to remove."),
                    jsonOptions, statusCode: StatusCodes.Status400BadRequest);
            }

            return await RunInvestigationCommandAsync(async () => Results.Json(
                await store.RemoveFigureAsync(operatorKey, investigationId, revision, figureId, context.RequestAborted).ConfigureAwait(false), jsonOptions),
                jsonOptions).ConfigureAwait(false);
        })
        .WithName("RemoveWorkstationInvestigationFigure").RequireAuthenticatedSession()
        .Produces<InvestigationDto>(200)
        .Produces<InvestigationProblemDto>(400)
        .Produces(401)
        .Produces<InvestigationProblemDto>(404)
        .Produces<InvestigationProblemDto>(409)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationInvestigationFreshness), async (string investigationId, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryResolveInvestigationStore(context, out var store, out var operatorKey, out var refusal))
                return refusal;

            var investigation = await store.GetAsync(operatorKey, investigationId, context.RequestAborted).ConfigureAwait(false);
            if (investigation is null)
                return InvestigationNotFound(jsonOptions);

            var pages = new List<InvestigationPageFreshnessDto>(investigation.Pages.Count);
            foreach (var page in investigation.Pages.Take(MaxInvestigationFreshnessChecks))
            {
                InvestigationRecordRead? current = page.Record is null
                    ? null
                    : await InvestigationRecordFingerprints.ReadAsync(context, page.Record, context.RequestAborted).ConfigureAwait(false);
                pages.Add(InvestigationRecordFingerprints.Compare(page, current));
            }

            var figures = new List<InvestigationFigureFreshnessDto>();
            foreach (var figure in (investigation.Figures ?? []).Take(FileInvestigationStore.MaxFiguresPerInvestigation))
            {
                var current = await InvestigationFigures.ReadCurrentAsync(context, figure.Source, context.RequestAborted).ConfigureAwait(false);
                figures.Add(InvestigationFigures.Compare(figure, current));
            }

            var time = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            return Results.Json(new InvestigationFreshnessDto(investigation.InvestigationId, investigation.Revision, time.GetUtcNow(), pages, figures), jsonOptions);
        })
        .WithName("GetWorkstationInvestigationFreshness").RequireAuthenticatedSession()
        .Produces<InvestigationFreshnessDto>(200)
        .Produces(401)
        .Produces<InvestigationProblemDto>(404)
        .Produces(501);
    }

    /// <summary>The reconciliation scope the change check uses: the same one the case's own read uses.</summary>
    internal static bool TryResolveInvestigationCaseScope(HttpContext context, out ReconciliationBreakQueueScope scope) =>
        TryResolveReconciliationBreakQueueScope(context, out scope);

    /// <summary>
    /// Normalizes the page and records the version its record has now, read as the caller. A record the
    /// caller cannot read keeps no fingerprint, so a later change check reports it as not checkable.
    /// </summary>
    private static async Task<InvestigationPageDto> CapturePageAsync(HttpContext context, string? route, string? label)
    {
        var page = FileInvestigationStore.NormalizePage(new InvestigationPageDto(route ?? string.Empty, label ?? string.Empty, default));
        var record = InvestigationRecordFingerprints.Recognize(page.Route);
        if (record is null)
            return page;

        var read = await InvestigationRecordFingerprints.ReadAsync(context, record, context.RequestAborted).ConfigureAwait(false);
        return page with
        {
            Record = record,
            Fingerprint = read.Outcome == InvestigationRecordReadOutcome.Found ? read.Fingerprint : null
        };
    }

    private static bool TryResolveInvestigationStore(
        HttpContext context,
        out IInvestigationStore store,
        out string operatorKey,
        out IResult refusal)
    {
        store = null!;
        operatorKey = string.Empty;
        refusal = Results.Empty;

        var resolved = context.RequestServices.GetService<IInvestigationStore>();
        if (resolved is null)
        {
            refusal = Results.Problem("Investigations are not registered on this host.", statusCode: StatusCodes.Status501NotImplemented);
            return false;
        }

        var key = ResolveOperatorPreferenceKey(context);
        if (key is null)
        {
            refusal = Results.Unauthorized();
            return false;
        }

        store = resolved;
        operatorKey = key;
        return true;
    }

    private static IResult InvestigationNotFound(JsonSerializerOptions jsonOptions) =>
        Results.Json(new InvestigationProblemDto("not_found", "This investigation no longer exists."),
            jsonOptions, statusCode: StatusCodes.Status404NotFound);

    private static IResult RevisionRequired(JsonSerializerOptions jsonOptions) =>
        Results.Json(new InvestigationProblemDto("revision_required", "Name the revision you are changing (expectedRevision)."),
            jsonOptions, statusCode: StatusCodes.Status400BadRequest);

    private static async Task<IResult> RunInvestigationCommandAsync(Func<Task<IResult>> command, JsonSerializerOptions jsonOptions)
    {
        try
        {
            return await command().ConfigureAwait(false);
        }
        catch (InvestigationException ex)
        {
            return Results.Json(new InvestigationProblemDto(ex.Code, ex.Message, ex.CurrentRevision), jsonOptions, statusCode: ex.StatusCode);
        }
    }
}
