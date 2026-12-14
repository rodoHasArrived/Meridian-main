using System.Text.Json;
using Meridian.Application.Services;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Maintenance;
using Meridian.Storage.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Extension methods for registering admin and maintenance API endpoints.
/// </summary>
public static class AdminEndpoints
{
    public static void MapAdminEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("").WithTags("Admin");

        // Maintenance schedule
        group.MapGet(UiApiRoutes.AdminMaintenanceSchedule, (HttpContext ctx, [FromServices] ArchiveMaintenanceScheduleManager? schedMgr) =>
        {
            if (!HasAdminMaintenancePermission(ctx))
                return EndpointHelpers.Forbidden();

            if (schedMgr is null)
                return Results.Json(new { schedules = Array.Empty<object>() }, jsonOptions);

            var schedules = schedMgr.GetAllSchedules();
            return Results.Json(new
            {
                schedules,
                summary = schedMgr.GetStatusSummary(),
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("GetAdminMaintenanceSchedule").RequirePermission(UserPermission.AdminMaintenance)
        .Produces(200);

        // Run maintenance
        group.MapPost(UiApiRoutes.AdminMaintenanceRun, async (
            HttpContext ctx,
            [FromServices] ScheduledArchiveMaintenanceService? maintService,
            MaintenanceRunRequest? req,
            CancellationToken ct) =>
        {
            if (!HasAdminMaintenancePermission(ctx))
                return EndpointHelpers.Forbidden();

            if (maintService is null)
                return Results.Json(new { error = "Maintenance service not available" }, jsonOptions, statusCode: 503);

            var taskType = Enum.TryParse<MaintenanceTaskType>(req?.TaskType, true, out var tt)
                ? tt : MaintenanceTaskType.HealthCheck;

            var execution = await maintService.ExecuteMaintenanceAsync(taskType, null, req?.TargetPaths, ct);
            return Results.Json(execution, jsonOptions);
        })
        .WithName("RunAdminMaintenance").RequirePermission(UserPermission.AdminMaintenance)
        .Produces(200)
        .Produces(503)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // Get maintenance run by ID
        group.MapGet(UiApiRoutes.AdminMaintenanceRunById, (HttpContext ctx, string runId, [FromServices] MaintenanceExecutionHistory? history) =>
        {
            if (!HasAdminMaintenancePermission(ctx))
                return EndpointHelpers.Forbidden();

            var execution = history?.GetExecution(runId);
            return execution is null ? Results.NotFound() : Results.Json(execution, jsonOptions);
        })
        .WithName("GetAdminMaintenanceRunById").RequirePermission(UserPermission.AdminMaintenance)
        .Produces(200)
        .Produces(404);

        // Maintenance history
        group.MapGet(UiApiRoutes.AdminMaintenanceHistory, (HttpContext ctx, int? limit, [FromServices] MaintenanceExecutionHistory? history) =>
        {
            if (!HasAdminMaintenancePermission(ctx))
                return EndpointHelpers.Forbidden();

            var executions = history?.GetRecentExecutions(limit ?? 50) ?? [];
            return Results.Json(new
            {
                executions,
                total = executions.Count,
                statistics = history?.GetStatistics(),
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("GetAdminMaintenanceHistory").RequirePermission(UserPermission.AdminMaintenance)
        .Produces(200);

        // Storage tiers
        group.MapGet(UiApiRoutes.AdminStorageTiers, async (HttpContext ctx, [FromServices] ITierMigrationService? tierService, CancellationToken ct) =>
        {
            if (!HasManageStoragePermission(ctx))
                return EndpointHelpers.Forbidden();

            if (tierService is null)
                return Results.Json(new { tiers = new Dictionary<string, object>() }, jsonOptions);

            var stats = await tierService.GetTierStatisticsAsync(ct);
            return Results.Json(new { tiers = stats.TierInfo, generatedAt = stats.GeneratedAt }, jsonOptions);
        })
        .WithName("GetAdminStorageTiers").RequirePermission(UserPermission.ManageStorage)
        .Produces(200);

        // Storage migrate
        group.MapPost(UiApiRoutes.AdminStorageMigrate, async (HttpContext ctx, string targetTier, [FromServices] ITierMigrationService? tierService, CancellationToken ct) =>
        {
            if (!HasManageStoragePermission(ctx))
                return EndpointHelpers.Forbidden();

            if (tierService is null)
                return Results.Json(new { error = "Tier migration service not available" }, jsonOptions, statusCode: 503);

            var plan = await tierService.PlanMigrationAsync(TimeSpan.FromDays(30), ct);
            return Results.Json(new
            {
                targetTier,
                plan,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("MigrateAdminStorage").RequirePermission(UserPermission.ManageStorage)
        .Produces(200)
        .Produces(503)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // Storage usage
        group.MapGet(UiApiRoutes.AdminStorageUsage, (HttpContext ctx, [FromServices] StorageOptions? storageOptions) =>
        {
            if (!HasManageStoragePermission(ctx))
                return EndpointHelpers.Forbidden();

            var rootPath = storageOptions?.RootPath ?? "data";
            long totalBytes = 0;
            int fileCount = 0;
            var breakdown = new Dictionary<string, object>();

            if (Directory.Exists(rootPath))
            {
                try
                {
                    var dirInfo = new DirectoryInfo(rootPath);
                    foreach (var subDir in dirInfo.GetDirectories())
                    {
                        var files = subDir.GetFiles("*", SearchOption.AllDirectories);
                        var dirBytes = files.Sum(f => f.Length);
                        totalBytes += dirBytes;
                        fileCount += files.Length;
                        breakdown[subDir.Name] = new { fileCount = files.Length, bytes = dirBytes };
                    }
                }
                catch (IOException) { /* return partial data if filesystem access fails */ }
                catch (UnauthorizedAccessException) { /* return partial data if permission denied */ }
            }

            return Results.Json(new
            {
                rootPath,
                totalBytes,
                fileCount,
                breakdown,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("GetAdminStorageUsage").RequirePermission(UserPermission.ManageStorage)
        .Produces(200);

        // Retention policies
        group.MapGet(UiApiRoutes.AdminRetention, (HttpContext ctx, [FromServices] ConfigStore store) =>
        {
            if (!HasManageStoragePermission(ctx))
                return EndpointHelpers.Forbidden();

            var config = store.Load();
            var maxSizeGb = config.Storage?.MaxTotalMegabytes.HasValue == true
                ? (double)config.Storage.MaxTotalMegabytes.Value / 1024
                : 100.0;
            return Results.Json(new
            {
                retentionDays = config.Storage?.RetentionDays ?? 365,
                maxStorageSizeGb = maxSizeGb,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("GetAdminRetention").RequirePermission(UserPermission.ManageStorage)
        .Produces(200);

        // Delete retention policy
        group.MapDelete(UiApiRoutes.AdminRetentionDelete, (HttpContext ctx, string policyId) =>
        {
            if (!HasManageStoragePermission(ctx))
                return EndpointHelpers.Forbidden();

            return Results.Json(new
            {
                deleted = true,
                policyId,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("DeleteAdminRetention").RequirePermission(UserPermission.ManageStorage)
        .Produces(200)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // Apply retention: runs the guarded Retention enforcement task. It used to answer
        // { applied: true } without doing anything, which the desktop reported as a completed run.
        group.MapPost(UiApiRoutes.AdminRetentionApply, async (
            HttpContext ctx,
            [FromServices] ScheduledArchiveMaintenanceService? maintService,
            AdminRetentionApplyRequest? req,
            CancellationToken ct) =>
        {
            if (!HasManageStoragePermission(ctx))
                return EndpointHelpers.Forbidden();

            if (maintService is null)
                return Results.Json(new { error = "Maintenance service not available" }, jsonOptions, statusCode: 503);

            // Without the disposition guard the sweep deletes by age alone, ignoring preservation
            // holds and retained backtests. That path is not started from an operator request.
            if (!maintService.IsRetentionDispositionGuarded)
            {
                return Results.Problem(
                    "Retention enforcement on this host is not guarded by preservation holds and retained dependents, so it is not started from here.",
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Retention enforcement is not guarded");
            }

            var dryRun = req?.DryRun ?? false;
            var execution = await maintService.ExecuteMaintenanceAsync(
                MaintenanceTaskType.RetentionEnforcement,
                new MaintenanceTaskOptions { DryRun = dryRun },
                null,
                ct);
            var result = execution.Result;
            var summary = result?.Summary ?? execution.ErrorMessage ?? "Retention enforcement did not report a result.";

            if (execution.Status is not (MaintenanceExecutionStatus.Completed or MaintenanceExecutionStatus.CompletedWithWarnings))
            {
                return Results.Problem(
                    $"Retention enforcement execution {execution.ExecutionId} ended {execution.Status}: {summary}",
                    statusCode: StatusCodes.Status500InternalServerError,
                    title: "Retention enforcement did not complete");
            }

            return Results.Json(new
            {
                executionId = execution.ExecutionId,
                status = execution.Status.ToString(),
                wasDryRun = dryRun,
                // A dry run deletes nothing; what it would delete is reported separately.
                filesDeleted = dryRun ? 0 : result?.FilesProcessed ?? 0,
                bytesFreed = dryRun ? 0L : result?.BytesSaved ?? 0L,
                filesWouldDelete = dryRun ? result?.FilesProcessed ?? 0 : (int?)null,
                bytesWouldFree = dryRun ? result?.BytesSaved ?? 0L : (long?)null,
                filesPreserved = result?.FilesSkipped ?? 0,
                filesFailed = result?.FilesFailed ?? 0,
                summary,
                receipts = UiApiRoutes.StorageLifecycleDispositionReceipts,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("ApplyAdminRetention").RequirePermission(UserPermission.ManageStorage)
        .WithDescription("Runs the Retention enforcement maintenance task, which deletes only expired market data that no preservation hold or retained dependent covers, and retains receipts. Send { \"dryRun\": true } to report what it would delete without deleting.")
        .Produces(200)
        .Produces(409)
        .Produces(500)
        .Produces(503)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // Cleanup preview
        group.MapGet(UiApiRoutes.AdminCleanupPreview, (HttpContext ctx, [FromServices] StorageOptions? storageOptions) =>
        {
            if (!HasManageStoragePermission(ctx))
                return EndpointHelpers.Forbidden();

            var rootPath = storageOptions?.RootPath ?? "data";
            var candidates = new List<object>();
            long reclaimableBytes = 0;

            if (Directory.Exists(rootPath))
            {
                try
                {
                    var cutoff = DateTime.UtcNow.AddDays(-(storageOptions?.RetentionDays ?? 365));
                    var dirInfo = new DirectoryInfo(rootPath);
                    foreach (var file in dirInfo.GetFiles("*", SearchOption.AllDirectories))
                    {
                        if (file.LastWriteTimeUtc < cutoff)
                        {
                            candidates.Add(new { path = file.FullName, sizeBytes = file.Length, lastModified = file.LastWriteTimeUtc });
                            reclaimableBytes += file.Length;
                        }
                    }
                }
                catch (IOException) { /* return partial data if filesystem access fails */ }
                catch (UnauthorizedAccessException) { /* return partial data if permission denied */ }
            }

            return Results.Json(new
            {
                candidateCount = candidates.Count,
                reclaimableBytes,
                candidates = candidates.Take(100),
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("GetAdminCleanupPreview").RequirePermission(UserPermission.ManageStorage)
        .Produces(200);

        // Execute cleanup
        group.MapPost(UiApiRoutes.AdminCleanupExecute, (HttpContext ctx) =>
        {
            if (!HasManageStoragePermission(ctx))
                return EndpointHelpers.Forbidden();

            return Results.Json(new
            {
                executed = false,
                message = "Cleanup requires explicit confirmation. Use preview first.",
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("ExecuteAdminCleanup").RequirePermission(UserPermission.ManageStorage)
        .Produces(200)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // Storage permissions
        group.MapGet(UiApiRoutes.AdminStoragePermissions, (HttpContext ctx, [FromServices] StorageOptions? storageOptions) =>
        {
            if (!HasManageStoragePermission(ctx))
                return EndpointHelpers.Forbidden();

            var rootPath = storageOptions?.RootPath ?? "data";
            var readable = false;
            var writable = false;

            try
            {
                readable = Directory.Exists(rootPath);
                if (readable)
                {
                    var testFile = Path.Combine(rootPath, $".write-test-{Guid.NewGuid():N}");
                    try
                    {
                        File.WriteAllText(testFile, "test");
                        File.Delete(testFile);
                        writable = true;
                    }
                    catch (IOException) { /* not writable due to I/O error */ }
                    catch (UnauthorizedAccessException) { /* not writable due to permission denied */ }
                }
            }
            catch (IOException) { /* not readable due to I/O error */ }
            catch (UnauthorizedAccessException) { /* not readable due to permission denied */ }

            return Results.Json(new { rootPath, readable, writable, timestamp = DateTimeOffset.UtcNow }, jsonOptions);
        })
        .WithName("GetAdminStoragePermissions").RequirePermission(UserPermission.ManageStorage)
        .Produces(200);

        // Admin selftest
        group.MapPost(UiApiRoutes.AdminSelftest, (HttpContext ctx, [FromServices] ConfigStore store) =>
        {
            if (!HasAdminMaintenancePermission(ctx))
                return EndpointHelpers.Forbidden();

            var config = store.Load();
            var checks = new List<object>
            {
                new { check = "config_loadable", passed = true },
                new { check = "data_root_exists", passed = Directory.Exists(config.DataRoot) },
                new { check = "data_root_writable", passed = IsWritable(config.DataRoot) },
                new { check = "symbols_configured", passed = (config.Symbols?.Length ?? 0) > 0 }
            };

            return Results.Json(new
            {
                passed = checks.All(c => ((dynamic)c).passed),
                checks,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("RunAdminSelftest").RequirePermission(UserPermission.AdminMaintenance)
        .Produces(200)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // Admin error codes — requires ViewDiagnostics (low-sensitivity enumeration)
        group.MapGet(UiApiRoutes.AdminErrorCodes, (HttpContext ctx) =>
        {
            if (!HasViewDiagnosticsPermission(ctx))
                return EndpointHelpers.Forbidden();

            var codes = Enum.GetValues<Meridian.Platform.Results.ErrorCode>()
                .Select(e => new { code = (int)e, name = e.ToString() });
            return Results.Json(new { errorCodes = codes, timestamp = DateTimeOffset.UtcNow }, jsonOptions);
        })
        .WithName("GetAdminErrorCodes").RequirePermission(UserPermission.ViewDiagnostics)
        .Produces(200);

        // Admin show config
        group.MapGet(UiApiRoutes.AdminShowConfig, (HttpContext ctx, [FromServices] ConfigStore store) =>
        {
            if (!HasViewConfigPermission(ctx))
                return EndpointHelpers.Forbidden();

            var config = store.Load();
            return Results.Json(new
            {
                dataSource = config.DataSource.ToString(),
                symbolCount = config.Symbols?.Length ?? 0,
                dataRoot = config.DataRoot,
                compress = config.Compress,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("GetAdminShowConfig").RequirePermission(UserPermission.ViewConfig)
        .Produces(200);

        // Admin quick check
        group.MapGet(UiApiRoutes.AdminQuickCheck, (HttpContext ctx, [FromServices] ConfigStore store) =>
        {
            if (!HasViewConfigPermission(ctx))
                return EndpointHelpers.Forbidden();

            var config = store.Load();
            return Results.Json(new
            {
                configLoaded = true,
                dataRoot = config.DataRoot,
                dataRootExists = Directory.Exists(config.DataRoot),
                symbolCount = config.Symbols?.Length ?? 0,
                dataSource = config.DataSource.ToString(),
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("GetAdminQuickCheck").RequirePermission(UserPermission.ViewConfig)
        .Produces(200);
    }

    private static bool HasAdminMaintenancePermission(HttpContext context) =>
        HasPermission(context, UserPermission.AdminMaintenance);

    private static bool HasManageStoragePermission(HttpContext context) =>
        HasPermission(context, UserPermission.ManageStorage);

    private static bool HasViewConfigPermission(HttpContext context) =>
        HasPermission(context, UserPermission.ViewConfig);

    private static bool HasViewDiagnosticsPermission(HttpContext context) =>
        HasPermission(context, UserPermission.ViewDiagnostics);

    private static bool HasPermission(HttpContext context, UserPermission required)
    {
        if (context.Items.TryGetValue(LoginSessionMiddleware.CurrentUserPermissionsKey, out var value) &&
            value is UserPermission current)
        {
            return (current & required) == required;
        }

        return false;
    }

    private static bool IsWritable(string path)
    {
        if (!Directory.Exists(path))
            return false;
        try
        {
            var testFile = Path.Combine(path, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(testFile, "test");
            File.Delete(testFile);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private sealed record MaintenanceRunRequest(string? TaskType, string[]? TargetPaths);

    /// <summary>Body for <c>POST /api/admin/retention/apply</c>; an empty body runs for real.</summary>
    public sealed record AdminRetentionApplyRequest(bool DryRun = false);
}
