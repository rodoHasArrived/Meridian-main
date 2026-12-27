namespace Meridian.Core.Config;

/// <summary>
/// Declares one workstation feature capability: its stable key, operator-facing copy, default
/// enablement, whether it can ever be switched off, the workspace it belongs to, and which
/// application surfaces actually read the switch.
/// </summary>
/// <param name="EnforcedBy">
/// The surfaces whose behaviour changes when the capability is switched off. A capability that no
/// surface reads can still be stored and toggled, but switching it off changes nothing; saying so
/// keeps the Settings toggle from reading as a working control. The declaration is checked against
/// the surfaces' source by regression tests, so it cannot silently drift from what they read.
/// </param>
/// <param name="DesktopPageTags">
/// Desktop shell page tags the switch hides when off. The desktop workstation refuses to open
/// them (showing why instead) and leaves them out of navigation.
/// </param>
/// <param name="SetupCapabilityId">
/// The Setup Assistant capability this feature depends on, when it has one. Switching a feature on
/// does not configure it; the linked capability says whether it can actually work here.
/// </param>
public sealed record FeatureCapabilityDescriptor(
    string CapabilityKey,
    string DisplayName,
    string Description,
    bool DefaultEnabled,
    bool IsPermanent,
    string? Workspace = null,
    FeatureCapabilitySurfaces EnforcedBy = FeatureCapabilitySurfaces.None,
    IReadOnlyList<string>? DesktopPageTags = null,
    string? SetupCapabilityId = null);

/// <summary>
/// Application surfaces that can honour a feature capability switch.
/// </summary>
[Flags]
public enum FeatureCapabilitySurfaces
{
    /// <summary>No surface reads the switch; turning it off changes nothing.</summary>
    None = 0,

    /// <summary>The browser workstation in <c>src/Meridian.Ui/dashboard</c>.</summary>
    BrowserWorkstation = 1,

    /// <summary>The WPF desktop workstation in <c>src/Meridian.Wpf</c>.</summary>
    WpfWorkstation = 2
}

public sealed record CapabilityChangedEvent(
    string CapabilityKey,
    bool IsEnabled);
