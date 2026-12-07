using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Storage.Lifecycle;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Research working sets: bounded, hash-identified selections of locally stored market data that
/// research can run against without a provider or network connection.
/// </summary>
/// <remarks>
/// Nothing here writes, moves or deletes market data. Sealing hashes stored partitions and retains a
/// manifest; verification re-reads them; retiring keeps the manifest as evidence and stops protecting
/// the data from retention. No endpoint exports or shares the data: Meridian does not record the
/// provider's licensing terms, so those rights are not established.
/// </remarks>
public static class ResearchWorkingSetEndpoints
{
    /// <summary>Body for retiring a working set.</summary>
    public sealed record RetireWorkingSetRequest(string Reason);

    /// <summary>One working set in a listing, without its partition list.</summary>
    public sealed record WorkingSetSummary(
        string WorkingSetId,
        string Name,
        string? Purpose,
        IReadOnlyList<string> Symbols,
        DateOnly From,
        DateOnly To,
        IReadOnlyList<string> EventTypes,
        string DatasetIdentity,
        int PartitionCount,
        long TotalBytes,
        int CoveredWeekdays,
        int ExpectedWeekdays,
        IReadOnlyList<string> Sources,
        ResearchWorkingSetUsageRights UsageRights,
        string SealedBy,
        DateTimeOffset SealedAtUtc,
        bool IsActive,
        DateTimeOffset? RetiredAtUtc,
        string? RetireReason);

    public static void MapResearchWorkingSetEndpoints(this WebApplication app, JsonSerializerOptions hostJsonOptions)
    {
        var jsonOptions = new JsonSerializerOptions(hostJsonOptions);
        jsonOptions.Converters.Add(new JsonStringEnumConverter());
        var group = app.MapGroup("").WithTags("Research working sets");

        // GET /api/storage/working-sets — every retained working set and any unreadable manifest
        group.MapGet(UiApiRoutes.StorageWorkingSets, async (HttpContext context, CancellationToken ct) =>
        {
            var store = context.RequestServices.GetService<IResearchWorkingSetStore>();
            if (store is null)
                return Unavailable();

            ResearchWorkingSetListing listing;
            try
            {
                listing = await store.ListAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable, title: "Working sets cannot be listed");
            }

            return Results.Json(new
            {
                complete = listing.IsComplete,
                problems = listing.Problems,
                workingSets = listing.WorkingSets.Select(Summarize).ToArray()
            }, jsonOptions);
        })
        .WithName("GetResearchWorkingSets")
        .Produces(200).Produces(503)
        .RequireAnyPermission(UserPermission.ViewHistoricalData, UserPermission.ViewStrategies, UserPermission.ManageStorage);

        // POST /api/storage/working-sets — hash the stored partitions in scope and retain a sealed manifest
        group.MapPost(UiApiRoutes.StorageWorkingSets, async (
            HttpContext context,
            ResearchWorkingSetRequest request,
            CancellationToken ct) =>
        {
            var store = context.RequestServices.GetService<IResearchWorkingSetStore>();
            if (store is null)
                return Unavailable();
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return EndpointHelpers.Forbidden(context);

            try
            {
                var manifest = await store.SealAsync(request, actor, ct).ConfigureAwait(false);
                return Results.Json(manifest, jsonOptions, statusCode: StatusCodes.Status201Created);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.UnprocessableEntity(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A partition changed or vanished while it was being hashed, or the manifest could not be
                // written (for example, the disk is full). Nothing was retained.
                return Results.Problem($"The working set was not sealed: {ex.Message}", statusCode: StatusCodes.Status409Conflict,
                    title: "Stored data could not be sealed");
            }
        })
        .WithName("SealResearchWorkingSet")
        .WithDescription("Hashes the stored market-data partitions for the symbols and dates and retains an immutable, content-identified manifest. Active working sets are preserved from market-data retention.")
        .Produces(201).Produces(400).Produces(403).Produces(409).Produces(422).Produces(503)
        .RequirePermission(UserPermission.ManageStorage)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // GET /api/storage/working-sets/{workingSetId} — the full manifest, including every sealed partition
        group.MapGet(UiApiRoutes.StorageWorkingSetById, async (HttpContext context, string workingSetId, CancellationToken ct) =>
        {
            var store = context.RequestServices.GetService<IResearchWorkingSetStore>();
            if (store is null)
                return Unavailable();

            try
            {
                var manifest = await store.GetAsync(workingSetId, ct).ConfigureAwait(false);
                return manifest is null ? NotFound() : Results.Json(manifest, jsonOptions);
            }
            catch (InvalidDataException ex)
            {
                return Unreadable(ex);
            }
        })
        .WithName("GetResearchWorkingSet")
        .Produces(200).Produces(404).Produces(409).Produces(503)
        .RequireAnyPermission(UserPermission.ViewHistoricalData, UserPermission.ViewStrategies, UserPermission.ManageStorage);

        // POST /api/storage/working-sets/{workingSetId}/verify — read-only: re-hash and compare with the seal
        group.MapPost(UiApiRoutes.StorageWorkingSetVerify, async (HttpContext context, string workingSetId, CancellationToken ct) =>
        {
            var store = context.RequestServices.GetService<IResearchWorkingSetStore>();
            if (store is null)
                return Unavailable();

            try
            {
                var verification = await store.VerifyAsync(workingSetId, ct).ConfigureAwait(false);
                return verification is null ? NotFound() : Results.Json(verification, jsonOptions);
            }
            catch (InvalidDataException ex)
            {
                return Unreadable(ex);
            }
        })
        .WithName("VerifyResearchWorkingSet")
        .WithDescription("Read-only. Re-hashes the sealed partitions and reports missing, modified and unsealed partitions in scope.")
        .Produces(200).Produces(404).Produces(409).Produces(503)
        .RequireAnyPermission(UserPermission.ViewHistoricalData, UserPermission.ViewStrategies, UserPermission.ManageStorage)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // POST /api/storage/working-sets/{workingSetId}/retire — keep the manifest, stop protecting the data
        group.MapPost(UiApiRoutes.StorageWorkingSetRetire, async (
            HttpContext context,
            string workingSetId,
            RetireWorkingSetRequest request,
            CancellationToken ct) =>
        {
            var store = context.RequestServices.GetService<IResearchWorkingSetStore>();
            if (store is null)
                return Unavailable();
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return EndpointHelpers.Forbidden(context);

            try
            {
                var retired = await store.RetireAsync(workingSetId, request?.Reason ?? string.Empty, actor, ct).ConfigureAwait(false);
                return retired is null ? NotFound() : Results.Json(retired, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidDataException ex)
            {
                return Unreadable(ex);
            }
        })
        .WithName("RetireResearchWorkingSet")
        .Produces(200).Produces(400).Produces(403).Produces(404).Produces(409).Produces(503)
        .RequirePermission(UserPermission.ManageStorage)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    internal static WorkingSetSummary Summarize(ResearchWorkingSetManifest manifest) => new(
        manifest.WorkingSetId,
        manifest.Name,
        manifest.Purpose,
        manifest.Symbols,
        manifest.From,
        manifest.To,
        manifest.EventTypes,
        manifest.DatasetIdentity,
        manifest.Entries.Count,
        manifest.TotalBytes,
        manifest.Coverage.Sum(static coverage => coverage.CoveredWeekdays),
        manifest.Coverage.Sum(static coverage => coverage.ExpectedWeekdays),
        manifest.Sources,
        manifest.UsageRights,
        manifest.SealedBy,
        manifest.SealedAtUtc,
        manifest.IsActive,
        manifest.RetiredAtUtc,
        manifest.RetireReason);

    private static IResult NotFound() => Results.NotFound(new { error = "No research working set has that id." });

    private static IResult Unreadable(InvalidDataException ex) =>
        Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict, title: "The working-set manifest cannot be read");

    private static IResult Unavailable() =>
        Results.Problem("Research working sets are not registered on this host.", statusCode: StatusCodes.Status503ServiceUnavailable);
}
