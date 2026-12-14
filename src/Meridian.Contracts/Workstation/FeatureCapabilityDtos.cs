namespace Meridian.Contracts.Workstation;

/// <summary>
/// The workstation's declared feature capabilities with their resolved state, plus configured
/// overrides that match no declared capability.
/// </summary>
/// <param name="Capabilities">Every declared capability, resolved against configuration.</param>
/// <param name="UnrecognizedOverrides">
/// Configured overrides whose key matches no declared capability. They change nothing at runtime
/// and usually mean a capability was renamed or removed, or the key was mistyped.
/// </param>
public sealed record FeatureCapabilitySettingsResponse(
    IReadOnlyList<FeatureCapabilityToggleDto> Capabilities,
    IReadOnlyList<FeatureCapabilityUnrecognizedOverrideDto>? UnrecognizedOverrides = null);

/// <summary>
/// One declared feature capability and how its current state was decided.
/// </summary>
/// <param name="Workspace">The operator workspace the capability belongs to, when declared.</param>
/// <param name="StateSource">
/// Which rule decided <paramref name="IsEnabled"/>: <c>Default</c>, <c>Override</c> or <c>Permanent</c>.
/// </param>
/// <param name="IsOverrideIgnored">
/// True when configuration turns a permanent capability off; the override has no effect.
/// </param>
/// <param name="EnforcedBy">
/// The workstation surfaces whose behaviour changes when the capability is switched off
/// (<c>BrowserWorkstation</c>, <c>WpfWorkstation</c>). Empty when no surface reads the switch.
/// </param>
/// <param name="EnforcementGap">
/// What switching the capability off would fail to change, or null when every workstation
/// surface honours it or it cannot be switched off.
/// </param>
public sealed record FeatureCapabilityToggleDto(
    string CapabilityKey,
    string DisplayName,
    string Description,
    bool IsEnabled,
    bool DefaultEnabled,
    bool IsPermanent,
    bool IsOverridden,
    bool CanToggle,
    string? DisabledReason,
    string? Workspace = null,
    string StateSource = "Default",
    bool IsOverrideIgnored = false,
    IReadOnlyList<string>? EnforcedBy = null,
    string? EnforcementGap = null);

/// <summary>
/// A configured feature-capability override whose key matches no declared capability.
/// </summary>
public sealed record FeatureCapabilityUnrecognizedOverrideDto(
    string CapabilityKey,
    bool ConfiguredValue);

public sealed record FeatureCapabilityToggleRequest(
    bool IsEnabled);
