using Meridian.Identity.Auth;
using System.Text.Json;
using Meridian.Application.Monitoring;
using Meridian.Application.Pipeline;
using Meridian.Application.Services;
using Meridian.Contracts.Api;
using Meridian.Contracts.Monitoring;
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
            [FromServices] StorageOptions? storageOptions,
            [FromServices] IFileMaintenanceService? fileMaint,
            CancellationToken ct) =>
        {
            var rootPath = storageOptions?.RootPath ?? "data";
            var exists = Directory.Exists(rootPath);
            long totalBytes = 0;
            int fileCount = 0;
            DateTimeOffset? usageAsOf = null;

            if (exists)
            {
                // Size and file count come from a shared scan reused for up to a minute, so a
                // polling client no longer walks the whole data root on every request.
                var usage = await Meridian.Ui.Shared.Services.StorageUsageCache.Shared
                    .GetAsync(rootPath, ct).ConfigureAwait(false);
                totalBytes = usage.TotalBytes;
                fileCount = usage.FileCount;
                usageAsOf = usage.ScannedAt;
            }

            return Results.Json(new
            {
                rootPath,
                exists,
                totalBytes,
                fileCount,
                usageAsOf,
                namingConvention = storageOptions?.NamingConvention.ToString() ?? "BySymbol",
                compressionEnabled = storageOptions?.Compress ?? false,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("GetHealthStorage").RequirePermission(UserPermission.ViewDiagnostics)
        .WithDescription("Returns storage health including root path existence, total size, and file count. Size and count come from a scan reused for up to 60 seconds; usageAsOf is when it ran.")
        .Produces(200);

        // Event stream health
        group.MapGet(UiApiRoutes.HealthEvents, ([FromServices] IEventMetrics? metrics) =>
        {
            return Results.Json(new
            {
                metricsAvailable = metrics != null,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("GetHealthEvents").RequirePermission(UserPermission.ViewDiagnostics)
        .WithDescription("Returns event stream health status and metrics availability.")
        .Produces(200);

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
}
