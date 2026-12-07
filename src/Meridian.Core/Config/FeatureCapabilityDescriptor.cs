namespace Meridian.Core.Config;

/// <summary>
/// Declares one workstation feature capability: its stable key, operator-facing copy, default
/// enablement, whether it can ever be switched off, and the workspace it belongs to.
/// </summary>
public sealed record FeatureCapabilityDescriptor(
    string CapabilityKey,
    string DisplayName,
    string Description,
    bool DefaultEnabled,
    bool IsPermanent,
    string? Workspace = null);

public sealed record CapabilityChangedEvent(
    string CapabilityKey,
    bool IsEnabled);
