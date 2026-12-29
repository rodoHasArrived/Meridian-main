using Meridian.Identity.Auth;
using System.Text.Json;
using Meridian.Application.Monitoring;
using Meridian.Application.Pipeline;
using Meridian.Application.Services;
using Meridian.Contracts.Api;
using Meridian.Contracts.Monitoring;
using Meridian.Contracts.Workstation;
using Meridian.Core.Monitoring.Core;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Platform.Diagnostics;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Extension methods for registering system health API endpoints.
/// Provides deep health checks for providers, storage, events, and diagnostics.
/// </summary>
public static class HealthEndpoints
{
    public static void MapHealthEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("").WithTags("Health");

        // Health summary (D7: OpenAPI typed annotations)
        group.MapGet(UiApiRoutes.HealthSummary, (
            [FromServices] StorageOptions? storageOptions,
            [FromServices] ProviderRegistry? registry,
            [FromServices] EventPipeline? pipeline) =>
        {
            var registrySummary = registry?.GetSummary();
            var summary = new HealthSummaryResponse
            {
                Timestamp = DateTimeOffset.UtcNow,
                Status = "operational",
                Providers = new HealthSummaryProviders
                {
                    Streaming = registrySummary?.StreamingCount ?? 0,
                    Backfill = registrySummary?.BackfillCount ?? 0,
                    SymbolSearch = registrySummary?.SymbolSearchCount ?? 0,
                    TotalEnabled = registrySummary?.TotalEnabled ?? 0
                },
                StorageHealthy = storageOptions != null,
                PipelineActive = pipeline != null
            };
            return Results.Json(summary, jsonOptions);
        })
        .WithName("GetHealthSummary").RequirePermission(UserPermission.ViewDiagnostics)
        .WithDescription("Returns a summary of system health including provider counts, storage status, and pipeline state.")
        .Produces<HealthSummaryResponse>(200);

        // Provider health
        group.MapGet(UiApiRoutes.HealthProviders, ([FromServices] ProviderRegistry? registry) =>
        {
            if (registry is null)
                return Results.Json(new { providers = Array.Empty<object>() }, jsonOptions);

            var diagnosticsByProviderId = ProviderConnectionDiagnosticsProjection.BuildByProviderId(registry);
            var providers = registry.GetAllProviders().Select(p =>
            {
                var diagnostics = ProviderConnectionDiagnosticsProjection.Find(
                    diagnosticsByProviderId,
                    p.Name,
                    p.DisplayName);
                var connectionState = ProviderExtendedEndpoints.ResolveConnectionState(
                    p.IsEnabled,
                    diagnostics?.LifecycleState,
                    diagnostics?.IsConnected);

                return new
                {
                    name = p.Name,
                    displayName = p.DisplayName,
                    type = p.ProviderType.ToString(),
                    priority = p.Priority,
                    isEnabled = p.IsEnabled,
                    isConnected = ProviderExtendedEndpoints.ResolveIsConnected(
                        p.IsEnabled,
                        diagnostics?.IsConnected),
                    connectionState,
                    diagnosticsAvailable = diagnostics is not null,
                    lifecycleState = diagnostics?.LifecycleState,
                    webSocketState = diagnostics?.WebSocketState,
                    isReconnecting = diagnostics?.IsReconnecting,
                    lastHeartbeatReceivedAt = diagnostics?.LastHeartbeatReceivedAt,
                    lastMessageReceivedAt = diagnostics?.LastMessageReceivedAt,
                    lastReconnectAttemptAt = diagnostics?.LastReconnectAttemptAt,
                    reconnectAttempts = diagnostics?.ReconnectAttempts,
                    lastFailureKind = diagnostics?.LastFailureKind,
                    capabilities = p.Capabilities
                };
            });

            return Results.Json(new { providers, timestamp = DateTimeOffset.UtcNow }, jsonOptions);
        })
        .WithName("GetHealthProviders").RequirePermission(UserPermission.ViewDiagnostics)
        .WithDescription("Returns health details for all registered providers including capabilities and status.")
        .Produces(200);

        // Provider diagnostics
        group.MapGet(UiApiRoutes.HealthProviderDiagnostics, (string provider, [FromServices] ProviderRegistry? registry) =>
        {
            if (registry is null)
                return Results.NotFound(new { error = "Provider registry not available" });

            var info = registry.GetAllProviders()
                .FirstOrDefault(p => ProviderIdentity.EqualsId(p.Name, provider));

            if (info is null)
                return Results.NotFound(new { error = $"Provider '{provider}' not found" });

            var diagnostics = ProviderConnectionDiagnosticsProjection.Find(
                ProviderConnectionDiagnosticsProjection.BuildByProviderId(registry),
                info.Name,
                info.DisplayName);
            var connectionState = ProviderExtendedEndpoints.ResolveConnectionState(
                info.IsEnabled,
                diagnostics?.LifecycleState,
                diagnostics?.IsConnected);

            return Results.Json(new
            {
                provider = info.Name,
                displayName = info.DisplayName,
                type = info.ProviderType.ToString(),
                priority = info.Priority,
                isEnabled = info.IsEnabled,
                isConnected = ProviderExtendedEndpoints.ResolveIsConnected(
                    info.IsEnabled,
                    diagnostics?.IsConnected),
                connectionState,
                diagnosticsAvailable = diagnostics is not null,
                lifecycleState = diagnostics?.LifecycleState,
                webSocketState = diagnostics?.WebSocketState,
                isReconnecting = diagnostics?.IsReconnecting,
                lastHeartbeatReceivedAt = diagnostics?.LastHeartbeatReceivedAt,
                lastMessageReceivedAt = diagnostics?.LastMessageReceivedAt,
                lastReconnectAttemptAt = diagnostics?.LastReconnectAttemptAt,
                reconnectAttempts = diagnostics?.ReconnectAttempts,
                lastFailureKind = diagnostics?.LastFailureKind,
                capabilities = info.Capabilities,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("GetHealthProviderDiagnostics").RequirePermission(UserPermission.ViewDiagnostics)
        .WithDescription("Returns diagnostic details for a specific provider including capabilities and configuration.")
        .Produces(200)
        .Produces(404);

        // Storage health
        group.MapGet(UiApiRoutes.HealthStorage, async (
            HttpContext context,
            [FromServices] SystemHealthChecker? healthChecker,
            CancellationToken ct) =>
        {
            // The data root is host configuration, never request input. StorageOptions is resolved
            // from the container here rather than bound as a handler parameter: CodeQL's
            // path-injection query treats minimal-API handler parameters as request data whatever
            // their binding source, which flagged this Directory.Exists and the usage scan.
            var storageOptions = context.RequestServices.GetService(typeof(StorageOptions)) as StorageOptions;
            var rootPath = storageOptions?.RootPath ?? "data";
            var response = new StorageHealthResponse
            {
                RootPath = rootPath,
                Exists = Directory.Exists(rootPath),
                NamingConvention = storageOptions?.NamingConvention.ToString() ?? "BySymbol",
                CompressionEnabled = storageOptions?.Compress ?? false,
            };

            if (response.Exists)
            {
                // Size and file count come from a shared scan reused for up to a minute, so a
                // polling client no longer walks the whole data root on every request.
                var usage = await Meridian.Ui.Shared.Services.StorageUsageCache.Shared
                    .GetAsync(rootPath, ct).ConfigureAwait(false);
                response.TotalBytes = usage.TotalBytes;
                response.FileCount = usage.FileCount;
                response.UsageAsOf = usage.ScannedAt;
            }

            if (healthChecker is not null)
            {
                // The checker samples on its own timer; fall back to a direct read only before its
                // first sample. Either way this is a volume-stats call, not a directory walk.
                var disks = healthChecker.GetSnapshot().DiskInfo;
                if (disks.Count == 0)
                    disks = healthChecker.GetDiskSpaceInfo();
                ApplyDataRootDisk(response, rootPath, disks);
            }

            response.Timestamp = DateTimeOffset.UtcNow;
            return Results.Json(response, jsonOptions);
        })
        .WithName("GetHealthStorage").RequirePermission(UserPermission.ViewDiagnostics)
        .WithDescription("Returns storage health including root path existence, total size, file count, and the free and total space of the volume that holds the root. Size and count come from a scan reused for up to 60 seconds; usageAsOf is when it ran.")
        .Produces<StorageHealthResponse>(200);

        // Monitoring alerts raised by this process, newest first
        group.MapGet(UiApiRoutes.HealthEvents, ([FromServices] IAlertDispatcher? dispatcher, int? limit) =>
        {
            return dispatcher is null
                ? Results.Problem("Monitoring alerts are not available on this host.", statusCode: StatusCodes.Status503ServiceUnavailable)
                : Results.Json(
                    dispatcher.GetRecentAlerts(Math.Clamp(limit ?? 50, 1, 200)).Select(ToSystemEvent).ToArray(),
                    jsonOptions);
        })
        .WithName("GetHealthEvents").RequirePermission(UserPermission.ViewDiagnostics)
        .WithDescription("Returns recent monitoring alerts, newest first. Accepts a limit from 1 to 200; the default is 50. Alerts are held in memory and start empty after a restart.")
        .Produces<SystemEventDto[]>(200)
        .Produces(503);

        // Service objectives and their latest readings
        group.MapGet(UiApiRoutes.HealthObjectives, ([FromServices] ServiceObjectiveMonitor? monitor) =>
        {
            return monitor is null
                ? Results.Problem("Service objectives are not evaluated on this host.", statusCode: StatusCodes.Status503ServiceUnavailable)
                : Results.Json(monitor.GetBoard(), jsonOptions);
        })
        .WithName("GetHealthObjectives").RequirePermission(UserPermission.ViewDiagnostics)
        .WithDescription("Returns every service objective with its latest reading, or the reason it is not measured.")
        .Produces<ServiceObjectiveBoardDto>(200)
        .Produces(503);

        // Health metrics
        group.MapGet(UiApiRoutes.HealthMetrics, ([FromServices] IEventMetrics? metrics, [FromServices] ErrorTracker? errorTracker) =>
        {
            var errors = errorTracker?.GetStatistics();
            return Results.Json(new
            {
                errors = errors != null ? new
                {
                    total = errors.TotalErrors,
                    inWindow = errors.ErrorsInWindow,
                    byType = errors.ByExceptionType
                } : null,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("GetHealthMetrics").RequirePermission(UserPermission.ViewDiagnostics)
        .WithDescription("Returns health-related metrics including error statistics and tracking data.")
        .Produces(200);

        // Test provider connection
        group.MapPost(UiApiRoutes.HealthProviderTest, (string provider, [FromServices] ProviderRegistry? registry) =>
        {
            if (registry is null)
                return Results.Json(new { success = false, error = "Provider registry not available" }, jsonOptions);

            var info = registry.GetAllProviders()
                .FirstOrDefault(p => ProviderIdentity.EqualsId(p.Name, provider));

            if (info is null)
                return Results.NotFound(new { error = $"Provider '{provider}' not found" });

            var diagnostics = ProviderConnectionDiagnosticsProjection.Find(
                ProviderConnectionDiagnosticsProjection.BuildByProviderId(registry),
                info.Name,
                info.DisplayName);

            return Results.Json(new
            {
                provider = info.Name,
                isEnabled = info.IsEnabled,
                reachable = ProviderExtendedEndpoints.ResolveIsConnected(
                    info.IsEnabled,
                    diagnostics?.IsConnected),
                connectionState = ProviderExtendedEndpoints.ResolveConnectionState(
                    info.IsEnabled,
                    diagnostics?.LifecycleState,
                    diagnostics?.IsConnected),
                diagnosticsAvailable = diagnostics is not null,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("TestHealthProvider").RequirePermission(UserPermission.ViewDiagnostics)
        .WithDescription("Returns current runtime connectivity diagnostics for a specific provider; reachability is null when no probe exists.")
        .Produces(200)
        .Produces(404)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // Diagnostics bundle
        group.MapGet(UiApiRoutes.HealthDiagnosticsBundle, async ([FromServices] DiagnosticBundleService? bundleService, CancellationToken ct) =>
        {
            if (bundleService is null)
                return Results.Json(new { error = "Diagnostic bundle service not available" }, jsonOptions, statusCode: 503);

            var result = await bundleService.GenerateAsync(new DiagnosticBundleOptions(), ct);
            return Results.Json(new
            {
                bundleId = result.BundleId,
                success = result.Success,
                sizeBytes = result.SizeBytes,
                filesIncluded = result.FilesIncluded,
                path = result.ZipPath,
                message = result.Message
            }, jsonOptions);
        })
        .WithName("GetHealthDiagnosticsBundle").RequirePermission(UserPermission.ViewDiagnostics)
        .WithDescription("Generates and returns a comprehensive diagnostics bundle for troubleshooting.")
        .Produces(200)
        .Produces(503);
    }

    /// <summary>
    /// Copies the reading for the volume that holds <paramref name="rootPath"/> onto
    /// <paramref name="response"/>. Leaves the disk fields null when no reading matches that volume,
    /// so a client never shows another drive's usage as the data root's.
    /// </summary>
    public static void ApplyDataRootDisk(
        StorageHealthResponse response,
        string rootPath,
        IReadOnlyList<DiskSpaceInfo> disks)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(disks);

        string? volume;
        try
        {
            volume = Path.GetPathRoot(Path.GetFullPath(rootPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        if (string.IsNullOrEmpty(volume))
            return;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var disk in disks)
        {
            if (!string.Equals(disk.DriveName, volume, comparison) || disk.TotalSpaceGb <= 0)
                continue;

            const double BytesPerGb = 1024d * 1024d * 1024d;
            response.DiskTotalBytes = (long)Math.Round(disk.TotalSpaceGb * BytesPerGb);
            response.DiskAvailableBytes = (long)Math.Round(disk.FreeSpaceGb * BytesPerGb);
            response.DiskUsedPercent = Math.Clamp(disk.UsedPercent, 0d, 100d);
            return;
        }
    }

    // The exception is left out: its text can carry connection details this permission does not cover.
    private static SystemEventDto ToSystemEvent(MonitoringAlert alert) => new(
        alert.Id,
        alert.Category.ToString(),
        alert.Severity.ToString(),
        alert.Source,
        alert.Title,
        alert.Message,
        alert.Timestamp,
        alert.Context?.ToDictionary(static pair => pair.Key, static pair => pair.Value?.ToString() ?? string.Empty));
}
