using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Meridian.Contracts.Api;

namespace Meridian.Ui.Services;

/// <summary>
/// Service for monitoring system health, connection diagnostics, and anomaly detection.
/// </summary>
public sealed class SystemHealthService
{
    private static readonly Lazy<SystemHealthService> _instance = new(() => new SystemHealthService());
    private readonly ISystemHealthApiClient _apiClient;

    public static SystemHealthService Instance => _instance.Value;

    private SystemHealthService()
        : this(new ApiClientSystemHealthApiClient(ApiClientService.Instance))
    {
    }

    internal SystemHealthService(ISystemHealthApiClient apiClient)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
    }

    /// <summary>
    /// Gets overall system health summary.
    /// </summary>
    public async Task<SystemHealthSummary?> GetHealthSummaryAsync(CancellationToken ct = default)
    {
        return (await _apiClient.GetWithResponseAsync<SystemHealthSummary>(UiApiRoutes.HealthSummary, ct).ConfigureAwait(false)).DataOrLoggedNull("Get system health summary");
    }

    /// <summary>
    /// Gets connection health for all providers.
    /// </summary>
    public async Task<List<ProviderHealth>?> GetProviderHealthAsync(CancellationToken ct = default)
    {
        return (await _apiClient.GetWithResponseAsync<List<ProviderHealth>>(UiApiRoutes.HealthProviders, ct).ConfigureAwait(false)).DataOrLoggedNull("Get provider health");
    }

    /// <summary>
    /// Gets the shared provider readiness command-center model.
    /// </summary>
    public async Task<ProviderReadinessSummaryDto?> GetProviderReadinessAsync(CancellationToken ct = default)
    {
        return (await _apiClient.GetWithResponseAsync<ProviderReadinessSummaryDto>(UiApiRoutes.ProviderReadiness, ct).ConfigureAwait(false)).DataOrLoggedNull("Get provider readiness");
    }

    /// <summary>
    /// Gets detailed diagnostics for a specific provider.
    /// </summary>
    public async Task<ProviderDiagnosticsSnapshot?> GetProviderDiagnosticsAsync(string provider, CancellationToken ct = default)
    {
        return (await _apiClient.GetWithResponseAsync<ProviderDiagnosticsSnapshot>(BuildProviderDiagnosticsRoute(provider), ct).ConfigureAwait(false)).DataOrLoggedNull("Get provider diagnostics");
    }

    /// <summary>
    /// Gets storage health status: data-root size and file count plus the free and total space of
    /// the volume that holds it, in the shape the host endpoint returns.
    /// </summary>
    public async Task<StorageHealthResponse?> GetStorageHealthAsync(CancellationToken ct = default)
    {
        return (await _apiClient.GetWithResponseAsync<StorageHealthResponse>(UiApiRoutes.HealthStorage, ct).ConfigureAwait(false)).DataOrLoggedNull("Get storage health");
    }

    /// <summary>
    /// Gets recent system events and errors.
    /// </summary>
    public async Task<List<SystemEvent>?> GetRecentEventsAsync(int limit = 50, CancellationToken ct = default)
    {
        return (await _apiClient.GetWithResponseAsync<List<SystemEvent>>(BuildRecentEventsRoute(limit), ct).ConfigureAwait(false)).DataOrLoggedNull("Get recent system events");
    }

    /// <summary>
    /// Gets system resource metrics.
    /// </summary>
    public async Task<SystemMetrics?> GetSystemMetricsAsync(CancellationToken ct = default)
    {
        return (await _apiClient.GetWithResponseAsync<SystemMetrics>(UiApiRoutes.HealthMetrics, ct).ConfigureAwait(false)).DataOrLoggedNull("Get system metrics");
    }

    /// <summary>
    /// Runs a connection test for a provider.
    /// </summary>
    public async Task<ConnectionTestResult?> TestConnectionAsync(string provider, CancellationToken ct = default)
    {
        return (await _apiClient.PostWithResponseAsync<ConnectionTestResult>(BuildProviderTestRoute(provider), null, ct).ConfigureAwait(false)).DataOrLoggedNull("Test provider connection");
    }

    /// <summary>
    /// Generates a diagnostic bundle.
    /// </summary>
    public async Task<DiagnosticBundle?> GenerateDiagnosticBundleAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // The health alias is a GET probe; generation is a POST on the diagnostics route.
        return (await _apiClient.PostWithResponseAsync<DiagnosticBundle>(UiApiRoutes.DiagnosticsBundle, new DiagnosticBundleRequest(), ct).ConfigureAwait(false)).DataOrLoggedNull("Generate diagnostic bundle");
    }

    internal static string BuildProviderDiagnosticsRoute(string provider)
        => UiApiRoutes.WithParam(UiApiRoutes.HealthProviderDiagnostics, "provider", provider);

    internal static string BuildRecentEventsRoute(int limit)
        => UiApiRoutes.WithQuery(
            UiApiRoutes.HealthEvents,
            string.Create(CultureInfo.InvariantCulture, $"limit={limit}"));

    internal static string BuildProviderTestRoute(string provider)
        => UiApiRoutes.WithParam(UiApiRoutes.HealthProviderTest, "provider", provider);
}

internal interface ISystemHealthApiClient
{
    Task<T?> GetAsync<T>(string endpoint, CancellationToken ct = default) where T : class;

    Task<T?> PostAsync<T>(string endpoint, object? body = null, CancellationToken ct = default) where T : class;

    /// <summary>
    /// Default implementations adapt legacy nullable-result implementations (e.g. test doubles)
    /// onto the <see cref="ApiResponse{T}"/> seam; a null result maps to a 404-style failure so
    /// <see cref="ApiResponseExtensions.DataOrLoggedNull{T}"/> stays silent, matching the legacy
    /// null path. Production implementations override these with true response pass-throughs.
    /// </summary>
    async Task<ApiResponse<T>> GetWithResponseAsync<T>(string endpoint, CancellationToken ct = default) where T : class
    {
        var data = await GetAsync<T>(endpoint, ct);
        return data is null
            ? ApiResponse<T>.Fail("No data returned.", statusCode: 404)
            : ApiResponse<T>.Ok(data);
    }

    async Task<ApiResponse<T>> PostWithResponseAsync<T>(string endpoint, object? body = null, CancellationToken ct = default) where T : class
    {
        var data = await PostAsync<T>(endpoint, body, ct);
        return data is null
            ? ApiResponse<T>.Fail("No data returned.", statusCode: 404)
            : ApiResponse<T>.Ok(data);
    }
}

internal sealed class ApiClientSystemHealthApiClient(ApiClientService apiClient) : ISystemHealthApiClient
{
    public async Task<T?> GetAsync<T>(string endpoint, CancellationToken ct = default) where T : class
        => (await apiClient.GetWithResponseAsync<T>(endpoint, ct).ConfigureAwait(false)).DataOrLoggedNull("System health API GET request");

    public async Task<T?> PostAsync<T>(string endpoint, object? body = null, CancellationToken ct = default) where T : class
        => (await apiClient.PostWithResponseAsync<T>(endpoint, body, ct).ConfigureAwait(false)).DataOrLoggedNull("System health API POST request");

    public Task<ApiResponse<T>> GetWithResponseAsync<T>(string endpoint, CancellationToken ct = default) where T : class
        => apiClient.GetWithResponseAsync<T>(endpoint, ct);

    public Task<ApiResponse<T>> PostWithResponseAsync<T>(string endpoint, object? body = null, CancellationToken ct = default) where T : class
        => apiClient.PostWithResponseAsync<T>(endpoint, body, ct);
}

// DTO classes for system health

/// <summary>
/// Summarizes system health, connections, latency, processed events, storage usage, alerts, and uptime.
/// </summary>
public sealed class SystemHealthSummary
{
    public string OverallStatus { get; set; } = "Unknown";
    public bool IsHealthy { get; set; }
    public int ActiveConnections { get; set; }
    public int HealthyConnections { get; set; }
    public int UnhealthyConnections { get; set; }
    public double AverageLatencyMs { get; set; }
    public long TotalEventsProcessed { get; set; }
    public long EventsLast24Hours { get; set; }
    public double StorageUsedPercent { get; set; }
    public int ActiveAlerts { get; set; }
    public DateTime LastUpdated { get; set; }
    public TimeSpan Uptime { get; set; }
}

/// <summary>
/// Describes a provider's connection lifecycle, event activity, failures, and current health issues.
/// </summary>
public sealed class ProviderHealth
{
    public string Provider { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
    public bool IsConnected { get; set; }
    public string Status { get; set; } = "Unknown";
    public string? LifecycleState { get; set; }
    public string? WebSocketState { get; set; }
    public bool? IsReconnecting { get; set; }
    public DateTimeOffset? LastHeartbeatReceivedAt { get; set; }
    public DateTimeOffset? LastMessageReceivedAt { get; set; }
    public DateTimeOffset? LastReconnectAttemptAt { get; set; }
    public int? ReconnectAttempts { get; set; }
    public string? LastFailureKind { get; set; }
    public double LatencyMs { get; set; }
    public DateTime? LastConnectedAt { get; set; }
    public DateTime? LastEventAt { get; set; }
    public int EventsPerSecond { get; set; }
    public int ErrorCount { get; set; }
    public string? LastError { get; set; }
    public List<string> Issues { get; set; } = new();
}

/// <summary>
/// Combines provider connection telemetry, active subscriptions, event counts, configuration, and diagnostic issues.
/// </summary>
public sealed class ProviderDiagnosticsSnapshot
{
    public string Provider { get; set; } = string.Empty;
    public bool IsConnected { get; set; }
    public string ConnectionState { get; set; } = string.Empty;
    public string? LifecycleState { get; set; }
    public string? WebSocketState { get; set; }
    public bool? IsReconnecting { get; set; }
    public double LatencyMs { get; set; }
    public int ReconnectAttempts { get; set; }
    public DateTimeOffset? LastHeartbeatReceivedAt { get; set; }
    public DateTimeOffset? LastMessageReceivedAt { get; set; }
    public DateTimeOffset? LastReconnectAttemptAt { get; set; }
    public string? LastFailureKind { get; set; }
    public DateTime? LastReconnectAt { get; set; }
    public List<string> ActiveSubscriptions { get; set; } = new();
    public Dictionary<string, int> EventCounts { get; set; } = new();
    public List<DiagnosticIssue> Issues { get; set; } = new();
    public Dictionary<string, object> Configuration { get; set; } = new();
}

/// <summary>
/// Describes a diagnostic finding's type, severity, explanation, and optional recommendation.
/// </summary>
public sealed class DiagnosticIssue
{
    public string Type { get; set; } = string.Empty;
    public string Severity { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? Recommendation { get; set; }
}

/// <summary>
/// Describes a timestamped system event with severity, source, message, and structured details.
/// </summary>
public sealed class SystemEvent
{
    private const string RaisedSuffix = ":raised";
    private const string RecoveredSuffix = ":recovered";

    /// <summary>Short summary of what happened, naming the objective or component.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>The summary and the detail in one line, for a list with a single text column.</summary>
    public string Describe() => string.IsNullOrWhiteSpace(Title) ? Message : $"{Title}. {Message}";

    /// <summary>
    /// True when <paramref name="events"/> also holds this alert's recovery. An alert whose reading was
    /// only lost is still open: nothing confirmed that the problem ended.
    /// </summary>
    public bool HasRecovered(IEnumerable<SystemEvent> events) =>
        Id.EndsWith(RaisedSuffix, StringComparison.Ordinal)
        && events.Any(other => other.Id == Id[..^RaisedSuffix.Length] + RecoveredSuffix);

    public string Id { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string Severity { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; }
    public Dictionary<string, object>? Details { get; set; }
}

/// <summary>
/// Captures timestamped process resources, event and byte rates, connections, and pending operations.
/// </summary>
public sealed class SystemMetrics
{
    public double CpuUsagePercent { get; set; }
    public long MemoryUsedBytes { get; set; }
    public long MemoryTotalBytes { get; set; }
    public double MemoryUsedPercent { get; set; }
    public int ThreadCount { get; set; }
    public int HandleCount { get; set; }
    public double EventsPerSecond { get; set; }
    public double BytesPerSecond { get; set; }
    public int ActiveConnections { get; set; }
    public int PendingOperations { get; set; }
    public DateTime Timestamp { get; set; }
}

/// <summary>
/// Reports a connection test's success, latency, message, and warnings.
/// </summary>
public sealed class ConnectionTestResult
{
    public bool Success { get; set; }
    public double LatencyMs { get; set; }
    public string Message { get; set; } = string.Empty;
    public List<string> Warnings { get; set; } = new();
}

/// <summary>
/// Identifies a created diagnostic bundle with its file location, size, time, and included sections.
/// </summary>
public sealed class DiagnosticBundle
{
    public string BundleId { get; set; } = string.Empty;

    /// <summary>Host route that downloads the archive; the host's own file path is never returned.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("downloadUrl")]
    public string FilePath { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonPropertyName("sizeBytes")]
    public long FileSizeBytes { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("generatedAtUtc")]
    public DateTime CreatedAt { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("filesIncluded")]
    public List<string> IncludedSections { get; set; } = new();
}
