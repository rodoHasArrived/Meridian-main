using System.Text.Json;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Endpoints for EDGAR reference-data ingest and local partition reads.
/// </summary>
public static class EdgarReferenceDataEndpoints
{
    private const int MaxEdgarIngestFilers = 250;

    public static void MapEdgarReferenceDataEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup(string.Empty).WithTags("EDGAR");

        group.MapPost(UiApiRoutes.SecurityMasterEdgarIngest, async (
            HttpContext httpContext,
            EdgarIngestRequest request,
            [FromServices] IEdgarIngestOrchestrator orchestrator,
            CancellationToken ct) =>
        {
            if (!HasPermission(httpContext, UserPermission.ModifySecurityMaster))
                return EndpointHelpers.Forbidden();

            if (!EndpointAuthorization.TryResolveActor(httpContext, out var actor))
                return Results.Unauthorized();

            var normalizedRequest = request with
            {
                InitiatedBy = actor,
                MaxFilers = request.MaxFilers is > 0 and <= MaxEdgarIngestFilers
                    ? request.MaxFilers
                    : MaxEdgarIngestFilers
            };

            // Under the Institutional profile the ingest stages new securities as governed creation drafts
            // through the same proposal the import plan uses, in the signed-in person's name.
            var workbench = httpContext.RequestServices.GetService<ISecurityMasterWorkbenchCommandService>();
            Func<CreateSecurityRequest, CancellationToken, Task<Guid>>? stageDraft = workbench is null
                ? null
                : async (security, token) => (await workbench.ProposeSecurityCreationAsync(
                    new ProposeSecurityCreationRequest(security, $"SEC EDGAR CIK {security.SourceRecordId}",
                        security.Reason ?? "EDGAR reference-data ingest", actor), token).ConfigureAwait(false)).RevisionId;

            var result = await orchestrator.IngestAsync(normalizedRequest, stageDraft, ct).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("IngestEdgarSecurityMaster").RequirePermission(UserPermission.ModifySecurityMaster)
        .Accepts<EdgarIngestRequest>("application/json")
        .Produces<EdgarIngestResult>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status403Forbidden)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet(UiApiRoutes.ReferenceDataEdgarFiler, async (
            string cik,
            [FromQuery] string? datasetId,
            [FromServices] IEdgarReferenceDataStore store,
            CancellationToken ct) =>
        {
            var record = datasetId is null
                ? await store.LoadFilerAsync(cik, ct).ConfigureAwait(false)
                : (await store.LoadResearchDatasetAsync(cik, datasetId, ct).ConfigureAwait(false))?.Filer;
            return record is null
                ? Results.NotFound()
                : Results.Json(record, jsonOptions);
        })
        .WithName("GetEdgarFiler").RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<EdgarFilerRecord>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        group.MapGet(UiApiRoutes.ReferenceDataEdgarFacts, async (
            string cik,
            [FromQuery] string? datasetId,
            [FromServices] IEdgarReferenceDataStore store,
            CancellationToken ct) =>
        {
            EdgarFactsRecord? record;
            if (datasetId is null)
                record = await store.LoadFactsAsync(cik, ct).ConfigureAwait(false);
            else
            {
                var dataset = await store.LoadResearchDatasetAsync(cik, datasetId, ct).ConfigureAwait(false);
                record = dataset is null ? null : new EdgarFactsRecord(
                    dataset.Filer.Cik, dataset.Facts, null, dataset.FirstRetainedUtc)
                {
                    ResearchDatasetId = dataset.DatasetId
                };
            }
            return record is null
                ? Results.NotFound()
                : Results.Json(record, jsonOptions);
        })
        .WithName("GetEdgarFacts").RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<EdgarFactsRecord>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        group.MapGet(UiApiRoutes.ReferenceDataEdgarSecurityData, async (
            string cik,
            [FromServices] IEdgarReferenceDataStore store,
            CancellationToken ct) =>
        {
            var record = await store.LoadSecurityDataAsync(cik, ct).ConfigureAwait(false);
            return record is null
                ? Results.NotFound()
                : Results.Json(record, jsonOptions);
        })
        .WithName("GetEdgarSecurityData").RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<EdgarSecurityDataRecord>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);
    }

    private static bool HasPermission(HttpContext context, UserPermission permission)
    {
        if (context.Items.TryGetValue(LoginSessionMiddleware.CurrentUserPermissionsKey, out var value) && value is UserPermission current)
            return (current & permission) == permission;

        return false;
    }
}
