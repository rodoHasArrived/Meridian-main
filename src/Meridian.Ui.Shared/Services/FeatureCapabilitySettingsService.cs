using Meridian.Core.Config;
using Meridian.Contracts.Workstation;
using CoreConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Reads and updates persisted feature capability settings for the workstation.
/// </summary>
public sealed class FeatureCapabilitySettingsService
{
    private readonly CoreConfigStore _configStore;
    private readonly IReadOnlyList<FeatureCapabilityDescriptor> _descriptors;

    public FeatureCapabilitySettingsService(
        CoreConfigStore configStore,
        IEnumerable<FeatureCapabilityDescriptor>? descriptors = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _descriptors = NormalizeDescriptors(descriptors);
    }

    public FeatureCapabilitySettingsResponse Get()
    {
        var overrides = FeatureCapabilityResolver.NormalizeOverrides(_configStore.Load().FeatureCapabilities?.Overrides);
        return BuildResponse(overrides);
    }

    /// <summary>
    /// Finds a declared capability by key, ignoring case and surrounding space.
    /// </summary>
    public FeatureCapabilityDescriptor? Find(string? capabilityKey)
    {
        if (string.IsNullOrWhiteSpace(capabilityKey))
        {
            return null;
        }

        var key = capabilityKey.Trim();
        return _descriptors.FirstOrDefault(
            item => string.Equals(item.CapabilityKey, key, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<FeatureCapabilitySettingsResponse?> SetAsync(
        string capabilityKey,
        bool isEnabled,
        CancellationToken ct = default)
    {
        var descriptor = Find(capabilityKey);
        if (descriptor is null)
        {
            return null;
        }

        var overrides = FeatureCapabilityResolver.NormalizeOverrides(_configStore.Load().FeatureCapabilities?.Overrides);
        overrides[descriptor.CapabilityKey] = descriptor.IsPermanent || isEnabled;
        await _configStore.SaveFeatureCapabilityOverridesAsync(overrides, ct).ConfigureAwait(false);
        return BuildResponse(overrides);
    }

    private FeatureCapabilitySettingsResponse BuildResponse(IReadOnlyDictionary<string, bool> overrides)
        => new(
            _descriptors.Select(descriptor =>
            {
                var resolution = FeatureCapabilityResolver.Resolve(descriptor, overrides);
                return new FeatureCapabilityToggleDto(
                    CapabilityKey: descriptor.CapabilityKey,
                    DisplayName: descriptor.DisplayName,
                    Description: descriptor.Description,
                    IsEnabled: resolution.IsEnabled,
                    DefaultEnabled: descriptor.DefaultEnabled,
                    IsPermanent: descriptor.IsPermanent,
                    IsOverridden: resolution.IsOverridden,
                    CanToggle: !descriptor.IsPermanent,
                    DisabledReason: descriptor.IsPermanent ? PermanentCapabilityReason : null,
                    Workspace: descriptor.Workspace,
                    StateSource: resolution.Source.ToString(),
                    IsOverrideIgnored: resolution.IsOverrideIgnored,
                    EnforcedBy: FeatureCapabilityResolver.DescribeEnforcingSurfaces(descriptor),
                    EnforcementGap: FeatureCapabilityResolver.DescribeEnforcementGap(descriptor),
                    DesktopPageTags: descriptor.DesktopPageTags ?? Array.Empty<string>(),
                    SetupCapabilityId: descriptor.SetupCapabilityId,
                    SetupCapabilityLabel: Meridian.Application.Setup.SetupAssistantPlanner.GetCapabilityLabel(descriptor.SetupCapabilityId));
            }).ToArray(),
            FeatureCapabilityResolver
                .FindUnrecognizedOverrides(_descriptors, overrides)
                .Select(static entry => new FeatureCapabilityUnrecognizedOverrideDto(entry.CapabilityKey, entry.ConfiguredValue))
                .ToArray());

    /// <summary>
    /// Why a permanent capability cannot be switched off.
    /// </summary>
    public const string PermanentCapabilityReason = "Required for workstation navigation.";

    private static IReadOnlyList<FeatureCapabilityDescriptor> NormalizeDescriptors(IEnumerable<FeatureCapabilityDescriptor>? descriptors)
    {
        if (descriptors is null)
        {
            return FeatureCapabilityCatalog.All;
        }

        if (ReferenceEquals(descriptors, FeatureCapabilityCatalog.All))
        {
            return FeatureCapabilityCatalog.All;
        }

        var supplied = descriptors.ToArray();
        return supplied.Length == 0
            ? FeatureCapabilityCatalog.All
            : supplied
                .GroupBy(static descriptor => descriptor.CapabilityKey, StringComparer.OrdinalIgnoreCase)
                .Select(static group => group.First())
                .OrderBy(static descriptor => descriptor.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
    }
}
