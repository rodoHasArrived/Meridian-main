using Meridian.Contracts.Api;

namespace Meridian.Ui.Services;

/// <summary>
/// Result envelope for provider-operations connection queries.
/// </summary>
public sealed class ProviderConnectionsResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public List<ProviderConnectionDto> Connections { get; set; } = [];
}

/// <summary>
/// Result envelope for provider-operations binding queries.
/// </summary>
public sealed class ProviderBindingsResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public List<ProviderBindingDto> Bindings { get; set; } = [];
}

/// <summary>
/// Result envelope for provider trust-snapshot queries.
/// </summary>
public sealed class ProviderTrustSnapshotsResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public List<ProviderTrustSnapshotDto> Snapshots { get; set; } = [];
}

/// <summary>
/// Result envelope for provider route preview queries.
/// </summary>
public sealed class ProviderRoutePreviewQueryResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public RoutePreviewResponse? Preview { get; set; }
}
