using System.Globalization;
using System.Linq;
using System.Text.Json;
using Meridian.Application.Backfill;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Api;
using Meridian.Core.Config;
using Meridian.Core.IO;
using Meridian.DataIntegration.Monitoring;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Failover;
using Meridian.Infrastructure.DataSources;
using Meridian.ProviderSdk;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Extension methods for registering extended provider API endpoints (failover, rate limits, capabilities, switching).
/// </summary>
public static class ProviderExtendedEndpoints
{
    public static void MapProviderExtendedEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapProviderValidationEndpoints(jsonOptions);
        app.MapProviderQuotaEndpoints(jsonOptions);
        var group = app.MapGroup("").WithTags("Providers");

        // Get provider by name
        group.MapGet(UiApiRoutes.ProviderById, (string providerName, [FromServices] ProviderRegistry? registry, [FromServices] ConfigStore store) =>
        {
            var catalogEntry = registry?.GetProviderCatalogEntry(providerName);
            if (catalogEntry is not null)
                return Results.Json(catalogEntry, jsonOptions);

            var cfg = store.Load();
            var source = cfg.DataSources?.Sources?.FirstOrDefault(s =>
                string.Equals(s.Name, providerName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.Id, providerName, StringComparison.OrdinalIgnoreCase));

            if (source is null)
                return Results.NotFound(new { error = $"Provider '{providerName}' not found" });

            return Results.Json(new
            {
                id = source.Id,
                name = source.Name,
                provider = source.Provider.ToString(),
                enabled = source.Enabled,
                priority = source.Priority,
                type = source.Type.ToString()
            }, jsonOptions);
        })
        .WithName("GetProviderByName").RequireAnyPermission(UserPermission.ViewConfig, UserPermission.ViewDiagnostics, UserPermission.ManageProviders, UserPermission.AdminMaintenance)
        .WithDescription("Returns configuration and catalog details for a specific provider by name or ID.")
        .Produces<ProviderCatalogEntry>(200)
        .Produces(404);

        // Failover configuration
        group.MapGet(UiApiRoutes.ProviderFailover, async (HttpContext context, [FromServices] ConfigStore store, [FromServices] ProviderRouteExplainabilityService explainabilityService, CancellationToken ct) =>
        {
            var cfg = store.Load();
            var selection = await ProviderEndpoints.PreviewRouteForRequestAsync(
                explainabilityService,
                context,
                new RoutePreviewRequest(
                    Capability: "RealtimeMarketData",
                    Symbol: cfg.Symbols?.FirstOrDefault()?.Symbol),
                ct).ConfigureAwait(false);

            return Results.Json(new
            {
                enabled = cfg.DataSources?.EnableFailover ?? true,
                timeoutSeconds = cfg.DataSources?.FailoverTimeoutSeconds ?? 30,
                sources = cfg.DataSources?.Sources?.OrderBy(s => s.Priority)
                    .Select(s => new { id = s.Id, name = s.Name, priority = s.Priority, enabled = s.Enabled })
                    .ToArray() ?? Array.Empty<object>(),
                selection,
                rankedAlternatives = selection.RankedAlternatives ?? Array.Empty<RoutePreviewCandidateDto>(),
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("GetProviderFailover").RequireAnyPermission(UserPermission.ViewConfig, UserPermission.ViewDiagnostics, UserPermission.ManageProviders, UserPermission.AdminMaintenance)
        .WithDescription("Returns current failover configuration including priority chain and timeout settings.")
        .Produces(200);

        // Both compatibility controls await the same committed runtime hand-off as /api/failover/force.
        group.MapPost(UiApiRoutes.ProviderFailoverTrigger, (
            HttpContext context, [FromServices] ConfigStore store,
            [FromServices] StreamingFailoverRegistry? registry, [FromServices] ILoggerFactory loggerFactory,
            FailoverTriggerRequest? req, CancellationToken ct) =>
            FailoverControlOperations.ExecuteAsync(context, store, registry, loggerFactory, jsonOptions,
                req?.RuleId, req?.TargetProvider, reset: false, ct))
        .WithName("TriggerProviderFailover").RequirePermission(UserPermission.ManageProviders)
        .AddEndpointFilter(EndpointAuthorization.Require(UserPermission.ManageProviders))
        .RequireWorkstationTenantScope()
        .WithDescription("Switches the live streaming provider and returns only after the hand-off commits.")
        .Produces(200).ProducesValidationProblem().ProducesProblem(404).ProducesProblem(409).ProducesProblem(503)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.ProviderFailoverReset, (
            HttpContext context, [FromServices] ConfigStore store,
            [FromServices] StreamingFailoverRegistry? registry, [FromServices] ILoggerFactory loggerFactory,
            FailoverTriggerRequest? req, CancellationToken ct) =>
            FailoverControlOperations.ExecuteAsync(context, store, registry, loggerFactory, jsonOptions,
                req?.RuleId, null, reset: true, ct))
        .WithName("ResetProviderFailover").RequirePermission(UserPermission.ManageProviders)
        .AddEndpointFilter(EndpointAuthorization.Require(UserPermission.ManageProviders))
        .RequireWorkstationTenantScope()
        .WithDescription("Returns the selected live failover rule to its configured primary provider.")
        .Produces(200).ProducesProblem(404).ProducesProblem(409).ProducesProblem(503)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // Rate limits
        group.MapGet(UiApiRoutes.ProviderRateLimits, (
            [FromServices] ProviderRegistry? registry,
            [FromServices] BackfillRoutingRuntime? routing,
            [FromServices] IEnumerable<IDataSource> dataSources) =>
        {
            return Results.Json(
                CreateRateLimitsResponse(registry, dataSources, DateTimeOffset.UtcNow, routing),
                jsonOptions);
        })
        .WithName("GetProviderRateLimits").RequireAnyPermission(UserPermission.ViewConfig, UserPermission.ViewDiagnostics, UserPermission.ManageProviders, UserPermission.AdminMaintenance)
        .WithDescription("Returns typed rate limit configuration and current runtime state for provider surfaces that expose diagnostics.")
        .Produces<ProviderRateLimitsResponse>(200);

        // Rate limit history
        group.MapGet(UiApiRoutes.ProviderRateLimitHistory, (string providerName, int? hours,
            [FromServices] ConfigStore store, [FromServices] StorageOptions? storageOptions,
            [FromServices] IAtomicFileWriter? writer) =>
        {
            var history = ProviderRateLimitHistory.ForDataRoot(storageOptions?.RootPath ?? store.GetDataRoot(),
                writer ?? new AtomicFileWriterAdapter());
            var rollupsAvailable = history.TryReadDailyRollups(providerName, out var rollups);
            return Results.Json(
                new ProviderRateLimitHistoryResponse(
                    providerName,
                    Math.Clamp(hours ?? 24, 1, 168),
                    history.Read(providerName, hours ?? 24),
                    DateTimeOffset.UtcNow,
                    IsAvailable: true,
                    Message: rollupsAvailable
                        ? "Recent events are held in memory. Daily totals retain the last seven UTC dates across host restarts."
                        : "Recent events are available. Durable daily totals may be incomplete.")
                {
                    DailyRollups = rollups,
                    DailyRollupsAvailable = rollupsAvailable
                },
                jsonOptions);
        })
        .WithName("GetProviderRateLimitHistory").RequireAnyPermission(UserPermission.ViewConfig, UserPermission.ViewDiagnostics, UserPermission.ManageProviders, UserPermission.AdminMaintenance)
        .WithDescription("Returns recent rate-limit events and durable UTC daily throttle and rotation totals.")
        .Produces<ProviderRateLimitHistoryResponse>(200);

        // Provider capabilities
        group.MapGet(UiApiRoutes.ProviderCapabilities, ([FromServices] ProviderRegistry? registry) =>
        {
            var catalog = registry?.GetProviderCatalog()
                .Select(p => new
                {
                    id = p.ProviderId,
                    name = p.DisplayName,
                    type = p.ProviderType.ToString(),
                    capabilities = p.Capabilities
                })
                .ToArray() ?? Array.Empty<object>();

            return Results.Json(new { providers = catalog, timestamp = DateTimeOffset.UtcNow }, jsonOptions);
        })
        .WithName("GetProviderCapabilities").RequireAnyPermission(UserPermission.ViewConfig, UserPermission.ViewDiagnostics, UserPermission.ManageProviders, UserPermission.AdminMaintenance)
        .WithDescription("Returns capability declarations for all registered providers.")
        .Produces(200);

        // Switch provider
        group.MapPost(UiApiRoutes.ProviderSwitch, async ([FromServices] ConfigStore store, ProviderSwitchRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.ProviderName))
                return Results.BadRequest(new { error = "Provider name is required" });

            if (!Enum.TryParse<DataSourceKind>(req.ProviderName, true, out var dataSource))
                return Results.BadRequest(new { error = $"Unknown provider: {req.ProviderName}" });

            await store.UpdateAsync(cfg => cfg with { DataSource = dataSource });

            return Results.Json(new
            {
                switched = true,
                provider = dataSource.ToString(),
                savedAsDefault = req.SaveAsDefault,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("SwitchProvider").RequirePermission(UserPermission.ManageProviders)
        .AddEndpointFilter(EndpointAuthorization.Require(UserPermission.ManageProviders))
        .WithDescription("Switches the active streaming data source to the specified provider.")
        .Produces(200)
        .Produces(400)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // Test provider
        group.MapPost(UiApiRoutes.ProviderTest, (string providerName, [FromServices] ProviderRegistry? registry) =>
        {
            var provider = registry?.GetAllProviders()
                .FirstOrDefault(p => ProviderIdentity.EqualsId(p.Name, providerName));
            var diagnostics = provider is null
                ? null
                : ProviderConnectionDiagnosticsProjection.Find(
                    ProviderConnectionDiagnosticsProjection.BuildByProviderId(registry),
                    provider.Name,
                    provider.DisplayName);
            var connectionState = provider is null
                ? "not-found"
                : !provider.IsEnabled
                    ? "disabled"
                    : diagnostics is null
                        ? "unavailable"
                        : ResolveConnectionState(provider.IsEnabled, diagnostics.LifecycleState, diagnostics.IsConnected);

            return Results.Json(new
            {
                provider = providerName,
                found = provider?.Name is not null,
                isEnabled = provider?.IsEnabled ?? false,
                reachable = provider is null
                    ? (bool?)null
                    : ResolveIsConnected(provider.IsEnabled, diagnostics?.IsConnected),
                connectionState,
                diagnosticsAvailable = diagnostics is not null,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("TestProvider").RequirePermission(UserPermission.ViewDiagnostics)
        .WithDescription("Returns live provider connection diagnostics when available; reachability is null when no runtime probe exists.")
        .Produces(200)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // Report retained configuration rather than invented global failure/cooldown thresholds.
        group.MapGet(UiApiRoutes.ProviderFailoverThresholds, ([FromServices] ConfigStore store) =>
        {
            var settings = store.Load().DataSources ?? new DataSourcesConfig();
            var rules = settings.FailoverRules ?? [];
            return Results.Json(new
            {
                maxConsecutiveFailures = rules.Length == 1 ? (int?)rules[0].FailoverThreshold : null,
                timeoutSeconds = settings.FailoverTimeoutSeconds,
                healthCheckIntervalSeconds = settings.HealthCheckIntervalSeconds,
                autoRecover = settings.AutoRecover,
                rules = rules.Select(rule => new
                {
                    rule.Id,
                    rule.FailoverThreshold,
                    rule.RecoveryThreshold,
                    rule.DataQualityThreshold,
                    rule.MaxLatencyMs
                }).ToArray(),
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("GetProviderFailoverThresholds").RequireAnyPermission(UserPermission.ViewConfig, UserPermission.ViewDiagnostics, UserPermission.ManageProviders, UserPermission.AdminMaintenance)
        .WithDescription("Returns configured failover timing and each rule's actual failure, recovery, quality and latency thresholds.")
        .Produces(200);

        // Provider health
        group.MapGet(UiApiRoutes.ProviderHealth, (
            [FromServices] ProviderRegistry? registry, [FromServices] ConfigStore? store) =>
        {
            var metricsStatus = TryLoadOptionalHealthMetrics(store);
            var diagnosticsByProviderId = ProviderConnectionDiagnosticsProjection.BuildByProviderId(registry);
            var providers = registry is null
                ? Array.Empty<object>()
                : registry.GetAllProviders().Select(p =>
                {
                    var diagnostics = ProviderConnectionDiagnosticsProjection.Find(
                        diagnosticsByProviderId,
                        p.Name,
                        p.DisplayName);
                    var isConnected = ResolveIsConnected(p.IsEnabled, diagnostics?.IsConnected);
                    var connectionState = ResolveConnectionState(
                        p.IsEnabled,
                        diagnostics?.LifecycleState,
                        diagnostics?.IsConnected);
                    var metrics = ProviderMetricsLookup.Find(metricsStatus, [], p.Name);
                    var averageLatencyMs = ProviderMetricsLookup.GetMeasuredAverageLatencyMs(metrics);

                    return (object)new
                    {
                        name = p.Name,
                        providerId = p.Name,
                        displayName = p.DisplayName,
                        providerName = p.DisplayName,
                        type = p.ProviderType.ToString(),
                        isEnabled = p.IsEnabled,
                        isConnected,
                        connectionState,
                        diagnosticsAvailable = diagnostics is not null,
                        healthy = !p.IsEnabled
                            ? false
                            : diagnostics is null ? (bool?)null : diagnostics.IsConnected,
                        // Connection state, lifetime attempts and the last failure cannot
                        // establish observation-window metrics or dataset completeness.
                        connectionStabilityScore = (double?)null,
                        averageLatencyMs,
                        latencyObservedAt = averageLatencyMs.HasValue ? metrics?.Timestamp : null,
                        latencyP99Ms = (double?)null,
                        latencyConsistencyScore = (double?)null,
                        dataCompletenessPercent = (double?)null,
                        reconnectsLastHour = (int?)null,
                        uptimePercent = (double?)null,
                        messagesPerSecond = (double?)null,
                        errorsLastHour = (int?)null,
                        lifecycleState = diagnostics?.LifecycleState,
                        webSocketState = diagnostics?.WebSocketState,
                        isReconnecting = diagnostics?.IsReconnecting,
                        lastHeartbeatReceivedAt = diagnostics?.LastHeartbeatReceivedAt,
                        lastMessageReceivedAt = diagnostics?.LastMessageReceivedAt,
                        lastReconnectAttemptAt = diagnostics?.LastReconnectAttemptAt,
                        reconnectAttempts = diagnostics?.ReconnectAttempts,
                        lastFailureKind = diagnostics?.LastFailureKind
                    };
                }).ToArray();

            return Results.Json(new { providers, timestamp = DateTimeOffset.UtcNow }, jsonOptions);
        })
        .WithName("GetProviderHealthStatus").RequireAnyPermission(UserPermission.ViewConfig, UserPermission.ViewDiagnostics, UserPermission.ManageProviders, UserPermission.AdminMaintenance)
        .WithDescription("Returns observed provider connection state and available measurements. Unmeasured performance fields are null.")
        .Produces(200);

        // Provider health dashboard — unified traffic-light summary
        group.MapGet(UiApiRoutes.ProvidersDashboard, ([FromServices] ProviderRegistry? registry, [FromServices] ConfigStore store) =>
        {
            var allProviders = registry?.GetAllProviders() ?? Array.Empty<ProviderInfo>();
            var metricsStatus = TryLoadOptionalHealthMetrics(store);
            var diagnosticsByProviderId = ProviderConnectionDiagnosticsProjection.BuildByProviderId(registry);

            var providerSummaries = allProviders.Select(p =>
            {
                var diagnostics = ProviderConnectionDiagnosticsProjection.Find(
                    diagnosticsByProviderId,
                    p.Name,
                    p.DisplayName);
                // Determine per-provider traffic-light colour
                var isConnected = ResolveIsConnected(p.IsEnabled, diagnostics?.IsConnected);
                var connectionState = ResolveConnectionState(
                    p.IsEnabled,
                    diagnostics?.LifecycleState,
                    diagnostics?.IsConnected);
                var trafficLight = !p.IsEnabled
                    ? "red"
                    : diagnostics is null
                        ? "unknown"
                        // A failed connection stays red while it is still being retried.
                        : diagnostics.IsReconnecting && connectionState != "failed"
                            ? "yellow"
                            : diagnostics.IsConnected ? "green" : "red";

                var metrics = ProviderMetricsLookup.Find(metricsStatus, [], p.Name);
                var averageLatencyMs = ProviderMetricsLookup.GetMeasuredAverageLatencyMs(metrics);
                if (p.IsEnabled && diagnostics?.IsConnected == true && averageLatencyMs > 500)
                    trafficLight = "yellow";

                return new
                {
                    name = p.Name,
                    displayName = p.DisplayName,
                    type = p.ProviderType.ToString(),
                    isEnabled = p.IsEnabled,
                    isConnected,
                    connectionState,
                    diagnosticsAvailable = diagnostics is not null,
                    trafficLight,
                    latencyMs = averageLatencyMs?.ToString("F1", CultureInfo.InvariantCulture),
                    latencyObservedAt = averageLatencyMs.HasValue ? metrics?.Timestamp : null,
                    lifecycleState = diagnostics?.LifecycleState,
                    lastHeartbeatReceivedAt = diagnostics?.LastHeartbeatReceivedAt,
                    lastMessageReceivedAt = diagnostics?.LastMessageReceivedAt,
                    lastReconnectAttemptAt = diagnostics?.LastReconnectAttemptAt,
                    reconnectAttempts = diagnostics?.ReconnectAttempts,
                    lastFailureKind = diagnostics?.LastFailureKind
                };
            }).ToArray();

            // Derive overall traffic light:
            //   green  = all enabled providers healthy
            //   yellow = at least one provider is yellow (degraded / high latency)
            //   red    = no enabled providers, or active failover detected
            var enabledCount = allProviders.Count(p => p.IsEnabled);
            var yellowCount = providerSummaries.Count(p => p.trafficLight == "yellow");
            var redCount = providerSummaries.Count(p => p.trafficLight == "red");
            var unknownCount = providerSummaries.Count(p => p.trafficLight == "unknown");

            var overallTrafficLight = enabledCount == 0 || redCount > 0
                ? "red"
                : yellowCount > 0
                    ? "yellow"
                    : unknownCount > 0 ? "unknown" : "green";

            var summary = overallTrafficLight switch
            {
                "green" => "All enabled providers report connected.",
                "yellow" => "Some providers degraded or showing elevated latency — failover may be active.",
                "red" => "Primary providers down — data collection at risk. Check provider credentials and connectivity.",
                _ => "Unknown"
            };

            return Results.Json(new
            {
                overallTrafficLight,
                summary,
                enabledProviders = enabledCount,
                totalProviders = allProviders.Count(),
                providers = providerSummaries,
                timestamp = DateTimeOffset.UtcNow
            }, jsonOptions);
        })
        .WithName("GetProvidersDashboard").RequireAnyPermission(UserPermission.ViewConfig, UserPermission.ViewDiagnostics, UserPermission.ManageProviders, UserPermission.AdminMaintenance)
        .WithDescription(
            "Returns a unified traffic-light health dashboard: green (all healthy), " +
            "yellow (some degraded/failover active), red (primary providers down).")
        .Produces(200);
    }

    private static ProviderMetricsStatus? TryLoadOptionalHealthMetrics(ConfigStore? store)
    {
        try
        {
            return store?.TryLoadProviderMetrics();
        }
        catch (InvalidDataException)
        {
            // The configuration determines the status-file location. A damaged config cannot
            // provide latency evidence, but the live registry can still report connection state.
            return null;
        }
    }

    internal static ProviderRateLimitsResponse CreateRateLimitsResponse(
        ProviderRegistry? registry,
        IEnumerable<IDataSource> dataSources,
        DateTimeOffset observedAt,
        BackfillRoutingRuntime? routing = null)
    {
        ArgumentNullException.ThrowIfNull(dataSources);
        var providers = new List<ProviderRateLimitSnapshotDto>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var historical = routing?.Current?.Providers ?? registry?.GetBackfillProviders()
            .Select(provider => new BackfillRoutingProvider(provider, provider.Priority)).ToArray() ?? [];
        foreach (var entry in historical)
        {
            var provider = entry.Provider;
            var snapshot = (provider as IProviderRateLimitDiagnosticsSource)?.GetRateLimitDiagnosticsSnapshot();
            var attempts = routing?.Admission?.GetStatus(provider.Name);
            var surface = snapshot?.Surface ?? ProviderRateLimitSurfaces.Historical;
            if (!keys.Add($"{provider.Name}:{surface}"))
                continue;

            providers.Add(new ProviderRateLimitSnapshotDto(
                Provider: provider.Name,
                Name: provider.Name,
                DisplayName: provider.DisplayName,
                Priority: entry.Priority,
                Capabilities: MapCapabilities(provider.Capabilities),
                Surface: surface,
                StateAvailable: snapshot?.StateAvailable == true,
                ObservedAt: snapshot?.ObservedAt ?? observedAt,
                RequestsInWindow: snapshot?.StateAvailable == true ? snapshot.RequestsInWindow : null,
                MaxRequestsPerWindow: snapshot?.MaxRequestsPerWindow ?? provider.MaxRequestsPerWindow,
                RemainingRequests: snapshot?.StateAvailable == true ? snapshot.RemainingRequests : null,
                WindowSeconds: (snapshot?.Window ?? provider.RateLimitWindow).TotalSeconds,
                UsageRatio: snapshot?.StateAvailable == true ? snapshot.UsageRatio : null,
                IsRateLimited: snapshot?.StateAvailable == true && snapshot.IsRateLimited,
                ResetAt: snapshot?.StateAvailable == true ? snapshot.ResetAt : null,
                Reason: snapshot?.Reason ?? "runtime-diagnostics-unavailable")
            {
                QuotaUnit = snapshot?.QuotaUnit ?? "requests",
                DailyUnitsUsed = snapshot?.DailyUnitsUsed,
                DailyMaximum = snapshot?.DailyMaximum,
                DailyResetsAt = snapshot?.DailyResetsAt,
                DailyResetPolicy = snapshot?.DailyResetPolicy,
                BackfillAttemptsInWindow = attempts?.RequestsInWindow,
                BackfillAttemptWindowSeconds = attempts?.Window.TotalSeconds
            });
        }

        foreach (var provider in registry?.GetStreamingProviders().OfType<IProviderRateLimitDiagnosticsSource>()
                     ?? Array.Empty<IProviderRateLimitDiagnosticsSource>())
        {
            var snapshot = provider.GetRateLimitDiagnosticsSnapshot();
            if (!keys.Add($"{snapshot.ProviderId}:{snapshot.Surface}"))
                continue;

            var metadata = (IProviderMetadata)provider;
            providers.Add(new ProviderRateLimitSnapshotDto(
                Provider: snapshot.ProviderId,
                Name: metadata.ProviderId,
                DisplayName: metadata.ProviderDisplayName,
                Priority: metadata.ProviderPriority,
                Capabilities: MapCapabilities(metadata.ProviderCapabilities),
                Surface: snapshot.Surface,
                StateAvailable: snapshot.StateAvailable,
                ObservedAt: snapshot.ObservedAt,
                RequestsInWindow: snapshot.StateAvailable ? snapshot.RequestsInWindow : null,
                MaxRequestsPerWindow: snapshot.MaxRequestsPerWindow,
                RemainingRequests: snapshot.StateAvailable ? snapshot.RemainingRequests : null,
                WindowSeconds: snapshot.Window.TotalSeconds,
                UsageRatio: snapshot.StateAvailable ? snapshot.UsageRatio : null,
                IsRateLimited: snapshot.StateAvailable && snapshot.IsRateLimited,
                ResetAt: snapshot.StateAvailable ? snapshot.ResetAt : null,
                Reason: snapshot.Reason)
            {
                QuotaUnit = snapshot.QuotaUnit,
                DailyUnitsUsed = snapshot.DailyUnitsUsed,
                DailyMaximum = snapshot.DailyMaximum,
                DailyResetsAt = snapshot.DailyResetsAt,
                DailyResetPolicy = snapshot.DailyResetPolicy
            });
        }

        foreach (var source in dataSources.OfType<IProviderRateLimitDiagnosticsSource>())
        {
            var snapshot = source.GetRateLimitDiagnosticsSnapshot();
            if (!keys.Add($"{snapshot.ProviderId}:{snapshot.Surface}"))
                continue;

            var dataSource = (IDataSource)source;
            providers.Add(new ProviderRateLimitSnapshotDto(
                Provider: snapshot.ProviderId,
                Name: snapshot.ProviderId,
                DisplayName: dataSource.DisplayName,
                Priority: dataSource.Priority,
                Capabilities: MapCapabilities(dataSource),
                Surface: snapshot.Surface,
                StateAvailable: snapshot.StateAvailable,
                ObservedAt: snapshot.ObservedAt,
                RequestsInWindow: snapshot.StateAvailable ? snapshot.RequestsInWindow : null,
                MaxRequestsPerWindow: snapshot.MaxRequestsPerWindow,
                RemainingRequests: snapshot.StateAvailable ? snapshot.RemainingRequests : null,
                WindowSeconds: snapshot.Window.TotalSeconds,
                UsageRatio: snapshot.StateAvailable ? snapshot.UsageRatio : null,
                IsRateLimited: snapshot.StateAvailable && snapshot.IsRateLimited,
                ResetAt: snapshot.StateAvailable ? snapshot.ResetAt : null,
                Reason: snapshot.Reason)
            {
                QuotaUnit = snapshot.QuotaUnit,
                DailyUnitsUsed = snapshot.DailyUnitsUsed,
                DailyMaximum = snapshot.DailyMaximum,
                DailyResetsAt = snapshot.DailyResetsAt,
                DailyResetPolicy = snapshot.DailyResetPolicy
            });
        }

        return new ProviderRateLimitsResponse(
            providers
                .OrderBy(provider => provider.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(provider => provider.Surface, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            observedAt);
    }

    internal static string ResolveConnectionState(
        bool isEnabled,
        string? lifecycleState,
        bool? isConnected)
    {
        if (!isEnabled)
            return "disabled";
        if (string.IsNullOrWhiteSpace(lifecycleState))
            return "unknown";

        return lifecycleState.Trim().ToLowerInvariant() switch
        {
            "connected" when isConnected == true => "connected",
            "reconnecting" => "reconnecting",
            "degraded" => "degraded",
            "connecting" => "connecting",
            "disconnecting" => "disconnecting",
            "disconnected" => "disconnected",
            "failed" => "failed",
            "notconfigured" => "not-configured",
            "configured" => "configured",
            _ => isConnected == true ? "connected" : "disconnected"
        };
    }

    internal static bool? ResolveIsConnected(bool isEnabled, bool? runtimeIsConnected)
        => isEnabled ? runtimeIsConnected : false;

    private static ProviderRateLimitCapabilitiesDto MapCapabilities(HistoricalDataCapabilities capabilities) => new(
        capabilities.AdjustedPrices,
        capabilities.Intraday,
        capabilities.Dividends,
        capabilities.Splits,
        capabilities.Quotes,
        capabilities.Trades,
        capabilities.Auctions,
        capabilities.SupportedMarkets.ToArray());

    private static ProviderRateLimitCapabilitiesDto MapCapabilities(IDataSource source)
    {
        var capabilities = source.Capabilities;
        return new ProviderRateLimitCapabilitiesDto(
            capabilities.HasFlag(DataSourceCapabilities.HistoricalAdjustedPrices),
            capabilities.HasFlag(DataSourceCapabilities.HistoricalIntradayBars),
            capabilities.HasFlag(DataSourceCapabilities.HistoricalDividends),
            capabilities.HasFlag(DataSourceCapabilities.HistoricalSplits),
            capabilities.HasFlag(DataSourceCapabilities.HistoricalTicks),
            capabilities.HasFlag(DataSourceCapabilities.HistoricalTicks),
            Auctions: false,
            source.SupportedMarkets.ToArray());
    }

    private static ProviderRateLimitCapabilitiesDto MapCapabilities(ProviderCapabilities capabilities) => new(
        capabilities.SupportsAdjustedPrices,
        capabilities.SupportsIntraday,
        capabilities.SupportsDividends,
        capabilities.SupportsSplits,
        capabilities.SupportsRealtimeQuotes || capabilities.SupportsHistoricalQuotes,
        capabilities.SupportsRealtimeTrades || capabilities.SupportsHistoricalTrades,
        capabilities.SupportsHistoricalAuctions,
        capabilities.SupportedMarkets.ToArray());

    private sealed record FailoverTriggerRequest(string? TargetProvider = null, string? RuleId = null);
    private sealed record ProviderSwitchRequest(string? ProviderName, bool SaveAsDefault);
}
