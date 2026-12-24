using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrations;
using Meridian.ProviderSdk;
using ManifestConnection = Meridian.Contracts.Integrations.ProviderConnectionDto;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// Describes connections set up through an integration manifest in the same terms as routed ones.
/// They import records on their own path: the router never selects them, so nothing here makes a
/// capability routable, and none of their rows can read as configured for routing.
/// </summary>
internal static class ManifestConnectionReports
{
    internal const string Source = "IntegrationManifest";
    internal const string NotStated = "NotStated";
    internal const string DeclaredByManifest = "DeclaredByManifest";
    internal const string NotRouted = "NotRouted";

    internal const string ScopeNote =
        "This connection was set up through an integration manifest. It imports records on its own path, and Meridian's provider routing never selects it.";

    internal const string UnreadableNote =
        "Connections set up through integration manifests could not be read, so any that exist are missing from this view.";

    /// <summary>
    /// The tenant's manifest connections. Null when the retained records could not be read, which is
    /// not the same as having none; when the view has no routed connection to carry that note
    /// (<paramref name="hasRoutedConnections"/> is false) the failure is thrown instead. A store that cannot scope to a tenant contributes nothing, and
    /// connections saved without a tenant have no owner to report them to.
    /// </summary>
    internal static async Task<IReadOnlyList<ManifestConnection>?> ReadAsync(
        IProviderIntegrationManifestStore? store, string tenantId, bool hasRoutedConnections, CancellationToken ct)
    {
        if (store is not IProviderIntegrationTenantManifestStoreFactory factory)
            return [];

        try
        {
            return await factory.ForTenant(tenantId).ListConnectionsAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (hasRoutedConnections && ex is (IOException or UnauthorizedAccessException or JsonException))
        {
            return null;
        }
    }

    internal static ProviderConnectionCapabilityReportDto Build(
        ManifestConnection connection,
        IReadOnlyDictionary<ProviderCapabilityKind, ProviderSafetyPolicy> policies,
        IReadOnlySet<ProviderCapabilityKind> configuredPolicies)
    {
        var declared = connection.EnabledCapabilities.Distinct()
            .Select(name => (Name: name, Kind: IntegrationCapabilityMap.ToCanonical(name)))
            .ToArray();
        var rows = declared
            .Where(item => item.Kind is not null)
            .GroupBy(item => item.Kind!.Value)
            .OrderBy(group => group.Key)
            .Select(group =>
            {
                var policy = policies.TryGetValue(group.Key, out var configured) ? configured : ProviderSafetyPolicy.DefaultFor(group.Key);
                return new ProviderConnectionCapabilityRowDto(
                    Capability: group.Key.ToString(),
                    Support: DeclaredByManifest,
                    State: NotRouted,
                    Reason: $"The connection's integration manifest imports this. The import is in state '{connection.State}'. Provider routing never selects it.",
                    IsAccountCapability: ProviderSafetyModes.IsAccountCapability(group.Key),
                    SendsInstructions: ProviderConnectionCapabilitySupport.IsInstructionCapability(group.Key),
                    EnabledBindingCount: 0,
                    AccountScopedBindingCount: 0,
                    SafetyMode: policy.Mode.ToString(),
                    RequiresExplicitBinding: policy.RequireExplicitBinding,
                    RequiresProductionReady: policy.RequireProductionReady,
                    PolicyIsDefault: !configuredPolicies.Contains(group.Key),
                    DeclaredBy: $"Integration manifest '{connection.ManifestId}' ({string.Join(", ", group.Select(item => item.Name))})");
            })
            .ToArray();

        var notes = new List<string> { ScopeNote };
        var unmapped = declared.Where(item => item.Kind is null).Select(item => item.Name.ToString()).ToArray();
        if (unmapped.Length > 0)
            notes.Add($"The manifest also declares {string.Join(", ", unmapped)}, which Meridian's capability list has no equivalent for.");

        return new ProviderConnectionCapabilityReportDto(
            ConnectionId: connection.ConnectionId,
            DisplayName: connection.ConnectionName,
            ProviderFamilyId: connection.ProviderId,
            // A manifest connection states neither, so neither is guessed from its provider or capabilities.
            ConnectionType: NotStated,
            ConnectionMode: NotStated,
            Enabled: connection.State is ProviderIntegrationActivationStateDto.Active,
            ProductionReady: false,
            ExternalAccountId: null,
            Certification: null,
            Capabilities: rows,
            Notes: notes)
        { Source = Source };
    }
}
