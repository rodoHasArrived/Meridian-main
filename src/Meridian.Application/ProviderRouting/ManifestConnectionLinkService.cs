using Meridian.Contracts.Integrations;
using Meridian.Core.Config;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// Records that a connection set up through an integration manifest and a routed connection are the
/// same relationship. The link is kept apart from both records, so saving it cannot change an
/// import's activation state, a credential, a binding or what the router selects.
/// </summary>
public sealed class ManifestConnectionLinkService(
    UI.ConfigStore configStore,
    IProviderIntegrationManifestStore? manifests = null,
    TimeProvider? timeProvider = null,
    ILogger<ManifestConnectionLinkService>? logger = null)
{
    private readonly ILogger _logger = logger ?? NullLogger<ManifestConnectionLinkService>.Instance;

    /// <summary>
    /// Links the manifest connection to one of the tenant's routed connections, or removes the link
    /// when <paramref name="routingConnectionId"/> is blank. Null when the tenant has no such
    /// manifest connection. A routed connection that is missing, retired or owned by someone else is
    /// refused in the same words, so the answer does not reveal which.
    /// </summary>
    public async Task<ManifestConnectionLinkDto?> SetForTenantAsync(
        string manifestConnectionId, string tenantId, string? routingConnectionId, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestConnectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (manifests is not IProviderIntegrationTenantManifestStoreFactory factory)
            throw new InvalidOperationException("This host does not retain integration manifest connections by tenant.");

        var tenant = tenantId.Trim();
        var store = factory.ForTenant(tenant);
        var connection = await store.GetConnectionAsync(manifestConnectionId.Trim(), ct).ConfigureAwait(false);
        if (connection is null)
            return null;

        string? target = null;
        if (!string.IsNullOrWhiteSpace(routingConnectionId))
        {
            target = OwnedBy(configStore.Load(), tenant)
                .FirstOrDefault(candidate => string.Equals(candidate.ConnectionId, routingConnectionId.Trim(), StringComparison.OrdinalIgnoreCase))
                ?.ConnectionId
                ?? throw new InvalidOperationException("No connection with that identity is available to link to.");
        }

        var link = new ManifestConnectionLinkDto(
            connection.ConnectionId, target, actor, (timeProvider ?? TimeProvider.System).GetUtcNow());
        await store.SaveConnectionLinkAsync(link, ct).ConfigureAwait(false);
        _logger.LogInformation(
            "Manifest connection {ManifestConnectionId} link set to routed connection {RoutingConnectionId} for tenant {TenantId} by {Actor}.",
            link.ConnectionId, target ?? "(none)", tenant, actor);
        return link;
    }

    /// <summary>The tenant's routed connections. An identifier configured more than once has no single owner, so it is left out.</summary>
    internal static ProviderConnectionConfig[] OwnedBy(AppConfig config, string tenant)
        => (ProviderRoutingConfigExtensions.GetSection(config).Connections ?? [])
            .GroupBy(connection => connection.ConnectionId, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .Where(connection => string.Equals(connection.TenantId, tenant, StringComparison.Ordinal))
            .ToArray();
}
