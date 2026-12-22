using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Maintenance;
using Meridian.Storage.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Market-data lifecycle endpoints: host-side preservation holds, a read-only disposition preview
/// that explains what retention would delete or preserve, the retained disposal receipts, and a
/// read-only integrity check of partitions tier migration archived, and verified retrieval of an
/// archived partition back to its original location.
/// </summary>
/// <remarks>
/// Only the authenticated scope execution route may dispose of reviewed partitions. It uses
/// the same host retention sweep and per-file revalidation as automatic maintenance.
/// </remarks>
public static class StorageLifecycleEndpoints
{
    private const int MaxReceiptsReturned = 50;

    /// <summary>Body for releasing a hold.</summary>
    public sealed record ReleaseHoldRequest(string Reason);

    public static void MapStorageLifecycleEndpoints(this WebApplication app, JsonSerializerOptions hostJsonOptions)
    {
        // Decisions and authorities are read by people: emit their names, not ordinals.
        var jsonOptions = new JsonSerializerOptions(hostJsonOptions);
        jsonOptions.Converters.Add(new JsonStringEnumConverter());
        var group = app.MapGroup("").WithTags("Storage lifecycle");

        // GET /api/storage/lifecycle/holds — the host's hold register, active and released
        group.MapGet(UiApiRoutes.StorageLifecycleHolds, async (HttpContext context, CancellationToken ct) =>
        {
            var store = context.RequestServices.GetService<IMarketDataPreservationHoldStore>();
            if (store is null)
                return Unavailable();

            try
            {
                var snapshot = await store.ReadAsync(ct).ConfigureAwait(false);
                return Results.Json(new
                {
                    revision = snapshot.Revision,
                    activeCount = snapshot.ActiveHolds.Count(),
                    holds = snapshot.Holds
                }, jsonOptions);
            }
            catch (InvalidDataException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict, title: "The hold register cannot be read");
            }
        })
        .WithName("GetMarketDataPreservationHolds")
        .Produces(200).Produces(409).Produces(503)
        .RequireAnyPermission(UserPermission.ViewDiagnostics, UserPermission.ManageStorage);

        // POST /api/storage/lifecycle/holds — place a hold (never expires; released explicitly)
        group.MapPost(UiApiRoutes.StorageLifecycleHolds, async (
            HttpContext context,
            MarketDataPreservationHoldRequest request,
            CancellationToken ct) =>
        {
            var store = context.RequestServices.GetService<IMarketDataPreservationHoldStore>();
            if (store is null)
                return Unavailable();
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return EndpointHelpers.Forbidden(context);

            try
            {
                var hold = await store.PlaceAsync(request, actor, ct).ConfigureAwait(false);
                return Results.Json(hold, jsonOptions, statusCode: StatusCodes.Status201Created);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidDataException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict, title: "The hold register cannot be read");
            }
        })
        .WithName("PlaceMarketDataPreservationHold")
        .Produces(201).Produces(400).Produces(403).Produces(409).Produces(503)
        .RequirePermission(UserPermission.ManageStorage)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // POST /api/storage/lifecycle/holds/{holdId}/release — release with a reason; the record is kept
        group.MapPost(UiApiRoutes.StorageLifecycleHoldRelease, async (
            HttpContext context,
            string holdId,
            ReleaseHoldRequest request,
            CancellationToken ct) =>
        {
            var store = context.RequestServices.GetService<IMarketDataPreservationHoldStore>();
            if (store is null)
                return Unavailable();
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return EndpointHelpers.Forbidden(context);

            try
            {
                var released = await store.ReleaseAsync(holdId, request?.Reason ?? string.Empty, actor, ct).ConfigureAwait(false);
                return released is null
                    ? Results.NotFound(new { error = "No preservation hold has that id." })
                    : Results.Json(released, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidDataException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict, title: "The hold register cannot be read");
            }
        })
        .WithName("ReleaseMarketDataPreservationHold")
        .Produces(200).Produces(400).Produces(403).Produces(404).Produces(409).Produces(503)
        .RequirePermission(UserPermission.ManageStorage)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.StorageLifecycleScopePreview, (HttpContext context,
            RetentionScopeRequest request, CancellationToken ct) => HandleScopeAsync(context, request, false, jsonOptions, ct))
            .WithName("PreviewScopedRetention")
            .WithDescription("Review an exact local selection against configured host retention, holds and dependencies.")
            .Produces(200).Produces(400).Produces(401).Produces(403).Produces(409).Produces(503)
            .RequireAuthenticatedSession()
            .RequirePermission(UserPermission.ManageStorage)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.StorageLifecycleScopeExecute, (HttpContext context,
            RetentionScopeRequest request, CancellationToken ct) => HandleScopeAsync(context, request, true, jsonOptions, ct))
            .WithName("ExecuteScopedRetention")
            .WithDescription("Recheck and apply a one-use host preview for only its reviewed files. Disposal is irreversible.")
            .Produces(200).Produces(400).Produces(401).Produces(403).Produces(409).Produces(503)
            .RequireAuthenticatedSession()
            .RequirePermission(UserPermission.ManageStorage)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // GET /api/storage/lifecycle/disposition-preview — read-only: what retention would delete or preserve
        group.MapGet(UiApiRoutes.StorageLifecycleDispositionPreview, async (
            HttpContext context,
            int? retentionDays,
            int? maxItems,
            CancellationToken ct) =>
        {
            var assessor = context.RequestServices.GetService<MarketDataDispositionAssessor>();
            var options = context.RequestServices.GetService<StorageOptions>();
            if (assessor is null || options is null)
                return Unavailable();
            if (retentionDays is < 1)
                return Results.BadRequest(new { error = "retentionDays must be at least 1." });

            var policy = ResolvePolicy(options, retentionDays);
            var preview = await assessor.PreviewAsync(policy, maxItems ?? 500, ct).ConfigureAwait(false);
            return Results.Json(preview, jsonOptions);
        })
        .WithName("GetMarketDataDispositionPreview")
        .WithDescription("Read-only. Lists expired market-data files and whether retention may dispose of each, with the holds, retained dependents and dependency coverage behind each answer.")
        .Produces(200).Produces(400).Produces(503)
        .RequireAnyPermission(UserPermission.ViewDiagnostics, UserPermission.ManageStorage);

        // GET /api/storage/lifecycle/orphan-preview — read-only: what guarded orphan cleanup would delete or preserve
        group.MapGet(UiApiRoutes.StorageLifecycleOrphanPreview, async (
            HttpContext context,
            int? orphanAgeDays,
            int? maxItems,
            CancellationToken ct) =>
        {
            var assessor = context.RequestServices.GetService<MarketDataDispositionAssessor>();
            var maintenance = context.RequestServices.GetService<IFileMaintenanceService>();
            if (assessor is null || maintenance is null)
                return Unavailable();
            if (orphanAgeDays is < 1)
                return Results.BadRequest(new { error = "orphanAgeDays must be at least 1." });

            var report = await maintenance.FindOrphansAsync(ct).ConfigureAwait(false);
            var preview = await assessor.PreviewOrphansAsync(
                report.OrphanedFiles, orphanAgeDays ?? new MaintenanceTaskOptions().OrphanAgeDays, maxItems ?? 500, ct).ConfigureAwait(false);
            return Results.Json(preview, jsonOptions);
        })
        .WithName("GetMarketDataOrphanPreview")
        .WithDescription("Read-only. Lists DELETED_ and _temp orphan candidates and whether guarded cleanup may dispose of each, with the holds, retained dependents, scope and dependency coverage behind each answer.")
        .Produces(200).Produces(400).Produces(503)
        .RequireAnyPermission(UserPermission.ViewDiagnostics, UserPermission.ManageStorage);

        // GET /api/storage/lifecycle/disposition-receipts — retained evidence of past disposals
        group.MapGet(UiApiRoutes.StorageLifecycleDispositionReceipts, async (HttpContext context, CancellationToken ct) =>
        {
            var options = context.RequestServices.GetService<StorageOptions>();
            if (options is null)
                return Unavailable();

            try
            {
                var log = new MarketDataDispositionReceiptLog(options.RootPath);
                return Results.Json(await log.ReadSummaryAsync(MaxReceiptsReturned, ct).ConfigureAwait(false), jsonOptions);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "The disposition receipt log cannot be read");
            }
        })
        .WithName("GetMarketDataDispositionReceipts")
        .Produces(200).Produces(409).Produces(503)
        .RequireAnyPermission(UserPermission.ViewDiagnostics, UserPermission.ManageStorage);

        // GET /api/storage/lifecycle/archive-integrity — read-only: do archived partitions still match their receipts?
        group.MapGet(UiApiRoutes.StorageLifecycleArchiveIntegrity, async (HttpContext context, int? maxItems, CancellationToken ct) =>
        {
            var options = context.RequestServices.GetService<StorageOptions>();
            if (options is null)
                return Unavailable();

            try
            {
                var report = await new MarketDataArchiveIntegrityChecker(options.RootPath)
                    .CheckAsync(maxItems ?? 200, ct).ConfigureAwait(false);
                return Results.Json(report, jsonOptions);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict, title: "The tier transition receipt log cannot be read");
            }
        })
        .WithName("GetMarketDataArchiveIntegrity")
        .WithDescription("Read-only. Re-hashes market-data partitions that tier migration archived and compares each with the payload hash recorded when it was archived; also lists migrations that failed.")
        .Produces(200).Produces(409).Produces(503)
        .RequireAnyPermission(UserPermission.ViewDiagnostics, UserPermission.ManageStorage);

        // GET /api/storage/lifecycle/archive-retrieval/preview — read-only: can this archived partition be retrieved?
        group.MapGet(UiApiRoutes.StorageLifecycleArchiveRetrievalPreview, async (HttpContext context, string? logicalPath, CancellationToken ct) =>
        {
            var options = context.RequestServices.GetService<StorageOptions>();
            if (options is null)
                return Unavailable();

            try
            {
                var preview = await new MarketDataArchiveRetrievalService(options).PreviewAsync(logicalPath ?? string.Empty, ct).ConfigureAwait(false);
                return Results.Json(preview, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict, title: "The tier transition receipt log cannot be read");
            }
        })
        .WithName("PreviewMarketDataArchiveRetrieval")
        .WithDescription("Read-only. Re-hashes the latest verified archive of one logical partition and reports whether it can be copied back to its original location.")
        .Produces(200).Produces(400).Produces(409).Produces(503)
        .RequireAnyPermission(UserPermission.ViewDiagnostics, UserPermission.ManageStorage);

        // POST /api/storage/lifecycle/archive-retrieval — copy a verified archive back; never overwrites, never removes the archive
        group.MapPost(UiApiRoutes.StorageLifecycleArchiveRetrieval, async (
            HttpContext context,
            MarketDataArchiveRetrievalRequest request,
            CancellationToken ct) =>
        {
            var options = context.RequestServices.GetService<StorageOptions>();
            if (options is null)
                return Unavailable();
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return EndpointHelpers.Forbidden(context);

            try
            {
                var result = await new MarketDataArchiveRetrievalService(options).RetrieveAsync(request, actor, ct).ConfigureAwait(false);
                var status = result.Status switch
                {
                    MarketDataArchiveRetrievalStatus.Retrieved => StatusCodes.Status201Created,
                    MarketDataArchiveRetrievalStatus.Failed => StatusCodes.Status500InternalServerError,
                    _ => StatusCodes.Status409Conflict
                };
                return Results.Json(result, jsonOptions, statusCode: status);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict, title: "A lifecycle receipt log cannot be read");
            }
        })
        .WithName("RetrieveMarketDataArchive")
        .WithDescription("Copies the verified archive named by expectedReceiptId back to the partition's original location. Refuses a stale preview, an altered or unverifiable archive, and an occupied destination; keeps the archive and retains intent and outcome receipts.")
        .Produces(201).Produces(400).Produces(403).Produces(409).Produces(500).Produces(503)
        .RequirePermission(UserPermission.ManageStorage)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // GET /api/storage/lifecycle/archive-retrievals — retained retrieval evidence
        group.MapGet(UiApiRoutes.StorageLifecycleArchiveRetrievals, async (HttpContext context, CancellationToken ct) =>
        {
            var options = context.RequestServices.GetService<StorageOptions>();
            if (options is null)
                return Unavailable();

            try
            {
                var receipts = await new MarketDataArchiveRetrievalLog(options.RootPath).ReadAllAsync(ct).ConfigureAwait(false);
                return Results.Json(new
                {
                    totalReceipts = receipts.Count,
                    interruptedRetrievalIds = MarketDataArchiveRetrievalLog.InterruptedIds(receipts),
                    receipts = receipts.TakeLast(MaxReceiptsReturned).Reverse().ToArray()
                }, jsonOptions);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict, title: "The archive retrieval receipt log cannot be read");
            }
        })
        .WithName("GetMarketDataArchiveRetrievals")
        .Produces(200).Produces(409).Produces(503)
        .RequireAnyPermission(UserPermission.ViewDiagnostics, UserPermission.ManageStorage);

        // GET /api/storage/lifecycle/storage-usage — read-only: space used by each class of stored information
        group.MapGet(UiApiRoutes.StorageLifecycleStorageUsage, async (HttpContext context, CancellationToken ct) =>
        {
            var options = context.RequestServices.GetService<StorageOptions>();
            if (options is null)
                return Unavailable();

            var report = await new StorageUsageReporter(options).MeasureAsync(ct).ConfigureAwait(false);
            return Results.Json(report, jsonOptions);
        })
        .WithName("GetStorageUsageByInformationClass")
        .WithDescription("Read-only. Lists file sizes under the storage root and configured tiers and reports space by information class (market data, financial and operational records, lifecycle evidence, write-ahead logs, system state), market data by tier, event type and age, and partitions held in more than one tier.")
        .Produces(200).Produces(503)
        .RequireAnyPermission(UserPermission.ViewDiagnostics, UserPermission.ManageStorage);
    }

    private static async Task<IResult> HandleScopeAsync(HttpContext context, RetentionScopeRequest request,
        bool execute, JsonSerializerOptions jsonOptions, CancellationToken ct)
    {
        if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            return EndpointHelpers.Forbidden(context);
        var retention = context.RequestServices.GetService<MarketDataScopedRetention>();
        if (retention is null)
            return Unavailable();
        try
        {
            var result = execute
                ? await retention.ExecuteAsync(request, actor, ct).ConfigureAwait(false)
                : await retention.PreviewAsync(request, actor, ct).ConfigureAwait(false);
            return result is null
                ? Results.Conflict(new { error = "The host could not validate this selection. Review a new preview." })
                : Results.Json(result, jsonOptions);
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new { error = "Invalid storage root, selection or preview token." });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or TimeoutException or JsonException)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Host retention is unavailable. Inspect storage, policy and retained evidence.");
        }
    }

    /// <summary>
    /// The policy a preview applies: a typed period is a what-if; otherwise the host's configured
    /// period, or the sweep's built-in fallback labelled as such.
    /// </summary>
    internal static MarketDataRetentionPolicyBasis ResolvePolicy(StorageOptions options, int? whatIfDays)
    {
        if (whatIfDays is { } days)
        {
            return new MarketDataRetentionPolicyBasis(days, MarketDataRetentionPolicyAuthority.OperatorWhatIf,
                $"{days} days was entered for this preview; it is not the host's retention policy.");
        }

        if (options.RetentionDays is { } configured)
        {
            return new MarketDataRetentionPolicyBasis(configured, MarketDataRetentionPolicyAuthority.HostConfiguration,
                $"{configured} days from the host's configured storage retention. A maintenance schedule may override it.");
        }

        return new MarketDataRetentionPolicyBasis(365, MarketDataRetentionPolicyAuthority.ImplicitDefault,
            "365 days is the maintenance sweep's built-in fallback; no retention period is configured on the host.");
    }

    private static IResult Unavailable() =>
        Results.Problem("Market-data lifecycle services are not registered on this host.", statusCode: StatusCodes.Status503ServiceUnavailable);
}
