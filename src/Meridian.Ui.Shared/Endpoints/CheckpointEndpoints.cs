using Meridian.Identity.Auth;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using AppBackfillRequest = Meridian.Application.Backfill.BackfillRequest;
using BackfillCoordinator = Meridian.Application.Backfill.BackfillCoordinator;
using Meridian.Contracts.Backfill;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Extension methods for registering backfill checkpoint/resume API endpoints.
/// Exposes checkpoint semantics to users for job resumability and crash recovery (P0).
/// </summary>
public static class CheckpointEndpoints
{
    /// <summary>
    /// Maps all checkpoint and ingestion job API endpoints.
    /// </summary>
    public static void MapCheckpointEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("").WithTags("Checkpoints");

        // Get all checkpoint history
        group.MapGet(UiApiRoutes.BackfillCheckpoints, (BackfillCoordinator backfill, HttpContext context) =>
        {
            var status = backfill.TryReadLast()?.ForTenant(HttpContextWorkstationTenantContextAccessor.Resolve(context).TenantId);
            return status is null
                ? Results.Json(Array.Empty<object>(), jsonOptions)
                : Results.Json(new[] { status }, jsonOptions);
        })
        .WithName("GetBackfillCheckpoints").RequireAnyPermission(UserPermission.ViewHistoricalData, UserPermission.TriggerBackfill)
        .WithDescription("Returns checkpoint history for backfill jobs.")
        .Produces(200);

        // Per-symbol completeness validation signals (pass/warn/fail operator trust badges)
        group.MapGet(UiApiRoutes.BackfillCheckpointsValidation, (BackfillCoordinator backfill) =>
        {
            var lastRun = backfill.TryReadLast();

            // Prefer signals embedded in the last BackfillResult (new runs populate this).
            if (lastRun?.SymbolValidationSignals is { Length: > 0 } signals)
            {
                return Results.Json(new
                {
                    provider = lastRun.Provider,
                    from = lastRun.From,
                    to = lastRun.To,
                    runCompletedUtc = lastRun.CompletedUtc,
                    signals
                }, jsonOptions);
            }

            // Fallback: derive signals from persisted checkpoint + bar-count sidecars.
            // This handles runs performed before this feature was introduced.
            var checkpoints = backfill.TryReadSymbolCheckpoints();
            var barCounts = backfill.TryReadSymbolBarCounts();

            if (checkpoints is null || checkpoints.Count == 0)
                return Results.Json(new { signals = Array.Empty<object>() }, jsonOptions);

            var derived = checkpoints.Select(kv =>
            {
                long bars = barCounts is not null && barCounts.TryGetValue(kv.Key, out var barCount) ? barCount : 0L;
                return new
                {
                    symbol = kv.Key,
                    status = bars > 0 ? "Pass" : "Warn",
                    barsWritten = bars,
                    checkpointBarsWritten = (long?)null,
                    effectiveFrom = (DateOnly?)null,
                    effectiveTo = kv.Value,
                    reason = bars == 0 ? "No bar-count data available for this checkpoint (legacy run)" : (string?)null
                };
            }).ToArray();

            return Results.Json(new
            {
                provider = lastRun?.Provider,
                from = lastRun?.From,
                to = lastRun?.To,
                runCompletedUtc = lastRun?.CompletedUtc,
                signals = derived
            }, jsonOptions);
        })
        .WithName("GetCheckpointValidation").RequireAnyPermission(UserPermission.ViewHistoricalData, UserPermission.TriggerBackfill)
        .WithDescription("Returns per-symbol completeness signals (pass/warn/fail) for the last backfill run. Used as operator trust badges in the backfill UI.")
        .Produces(200);

        // Get resumable jobs (incomplete/failed checkpoints)
        group.MapGet(UiApiRoutes.BackfillCheckpointsResumable, (BackfillCoordinator backfill) =>
        {
            var status = backfill.TryReadLast();
            if (status is null || status.Success)
            {
                return Results.Json(Array.Empty<object>(), jsonOptions);
            }

            // Return failed jobs as resumable
            var resumable = new
            {
                status.Provider,
                status.Symbols,
                status.StartedUtc,
                status.CompletedUtc,
                IsResumable = !status.Success,
                status.BarsWritten,
                Reason = status.Success ? null : "Job did not complete successfully"
            };

            return Results.Json(new[] { resumable }, jsonOptions);
        })
        .WithName("GetResumableCheckpoints").RequireAnyPermission(UserPermission.ViewHistoricalData, UserPermission.TriggerBackfill)
        .WithDescription("Returns incomplete or failed backfill jobs that can be resumed.")
        .Produces(200);

        // Get checkpoint for a specific job
        group.MapGet(UiApiRoutes.BackfillCheckpointById, (string jobId, BackfillCoordinator backfill) =>
        {
            var status = backfill.TryReadLast();
            if (status is null)
            {
                return Results.NotFound(new { error = $"No checkpoint found for job {jobId}" });
            }

            return Results.Json(new
            {
                JobId = jobId,
                status.Provider,
                status.Symbols,
                status.StartedUtc,
                status.CompletedUtc,
                status.Success,
                status.BarsWritten,
                CanResume = !status.Success
            }, jsonOptions);
        })
        .WithName("GetCheckpointById").RequireAnyPermission(UserPermission.ViewHistoricalData, UserPermission.TriggerBackfill)
        .WithDescription("Returns checkpoint details for a specific backfill job.")
        .Produces(200)
        .Produces(404);

        // Get pending symbols for a checkpoint
        group.MapGet(UiApiRoutes.BackfillCheckpointPending, (string jobId, BackfillCoordinator backfill) =>
        {
            var status = backfill.TryReadLast();
            if (status is null)
            {
                return Results.NotFound(new { error = $"No checkpoint found for job {jobId}" });
            }

            // If job was successful, no pending symbols
            if (status.Success)
            {
                return Results.Json(new
                {
                    jobId,
                    provider = status.Provider,
                    from = status.From,
                    to = status.To,
                    pendingSymbols = Array.Empty<string>(),
                    count = 0,
                    completedCount = status.Symbols?.Length ?? 0
                }, jsonOptions);
            }

            // Use per-symbol checkpoints when available to return only the genuinely pending symbols.
            var allSymbols = status.Symbols ?? Array.Empty<string>();
            var symbolCheckpoints = backfill.TryReadSymbolCheckpoints();
            string[] pendingSymbols;

            if (symbolCheckpoints is { Count: > 0 })
            {
                // A symbol is still pending when either (a) it has no checkpoint at all, or
                // (b) its checkpoint date is before the requested To date, meaning bars are outstanding.
                pendingSymbols = allSymbols
                    .Where(s => !symbolCheckpoints.ContainsKey(s) ||
                                (status.To.HasValue && symbolCheckpoints[s] < status.To.Value))
                    .ToArray();
            }
            else
            {
                // No per-symbol data — fall back to reporting all symbols as potentially pending.
                pendingSymbols = allSymbols;
            }

            return Results.Json(new
            {
                jobId,
                provider = status.Provider,
                from = status.From,
                to = status.To,
                pendingSymbols,
                count = pendingSymbols.Length,
                completedCount = allSymbols.Length - pendingSymbols.Length
            }, jsonOptions);
        })
        .WithName("GetPendingSymbols").RequireAnyPermission(UserPermission.ViewHistoricalData, UserPermission.TriggerBackfill)
        .WithDescription("Returns symbols that still need processing for a resumable checkpoint.")
        .Produces(200)
        .Produces(404);

        // Resume a checkpoint (trigger backfill for pending symbols)
        group.MapPost(UiApiRoutes.BackfillCheckpointResume, async (
            string jobId,
            BackfillCoordinator backfill,
            HttpContext context) =>
        {
            var status = backfill.TryReadLast();
            if (status is null)
            {
                return Results.NotFound(new { error = $"No checkpoint found for job {jobId}" });
            }

            if (status.Success && status.SymbolValidationSignals.All(static signal => signal.Status == "Pass"))
            {
                return Results.BadRequest(new { error = "All requested symbols passed coverage validation. Nothing to resume." });
            }

            // Retry the same provider, range and data lane.
            try
            {
                var retainedGranularity = status.BatchReceipts?.FirstOrDefault()?.Granularity;
                var granularity = DataGranularityExtensions.TryParseValue(retainedGranularity, out var parsedGranularity)
                    ? parsedGranularity : DataGranularity.Daily;
                var request = new AppBackfillRequest(
                    status.Provider ?? "composite",
                    status.Symbols ?? Array.Empty<string>(),
                    status.From,
                    status.To ?? DateOnly.FromDateTime(DateTime.Today),
                    granularity,
                    ResumeFromCheckpoint: true);

                var result = await backfill.RunAsync(request, HttpContextWorkstationTenantContextAccessor.Resolve(context).TenantId, context.RequestAborted);

                return Results.Json(new
                {
                    accepted = true,
                    jobId,
                    resumed = true,
                    result.BarsWritten,
                    result.Success
                }, jsonOptions);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // The request was aborted; propagate so the host treats it as a cancellation
                // instead of reporting an error response to a client that is no longer listening.
                throw;
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = $"Resume failed: {ex.Message}" });
            }
        })
        .WithName("ResumeCheckpoint").RequirePermission(UserPermission.TriggerBackfill)
        .WithDescription("Resumes a failed or interrupted backfill job from its checkpoint.")
        .Produces(200)
        .Produces(400)
        .Produces(404);
    }
}
