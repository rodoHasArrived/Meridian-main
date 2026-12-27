using Meridian.Contracts.Extensibility;

namespace Meridian.Ui.Shared.Extensibility;

/// <summary>
/// Supplies extension registrations to the workstation catalog.
/// </summary>
public interface IExtensibilityCatalogProvider
{
    IReadOnlyList<ExtensibilityRegistrationDto> GetRegistrations();
}

/// <summary>Supplies host registration facts to the permission-protected catalog.</summary>
public interface IExtensionCapabilityProvider
{
    IReadOnlyList<ExtensionCapabilityDto> GetCapabilities();
}
