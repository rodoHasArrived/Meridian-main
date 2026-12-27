using Meridian.Contracts.Extensibility;
using Meridian.Core.Diagnostics;

namespace Meridian.Ui.Shared.Extensibility;

/// <summary>
/// Combines extension providers into the workstation extensibility catalog.
/// </summary>
public sealed class ExtensibilityCatalogService
{
    private readonly IReadOnlyList<IExtensibilityCatalogProvider> _providers;

    private readonly IReadOnlyList<IExtensionCapabilityProvider> _capabilities;

    public ExtensibilityCatalogService(IEnumerable<IExtensibilityCatalogProvider> providers,
        IEnumerable<IExtensionCapabilityProvider>? capabilities = null)
    {
        _providers = providers?.ToArray() ?? [];
        _capabilities = capabilities?.ToArray() ?? [];
    }

    public ExtensibilityCatalogDto GetCatalog(DateTimeOffset generatedAt)
    {
        var registrations = Validate(
            _providers.SelectMany(provider => provider.GetRegistrations().Select(item => (item, provider.GetType().Name))),
            "catalog registration", static item => item.RegistrationId, static item => item.OwningContext)
            .OrderBy(static registration => registration.Area)
            .ThenBy(static registration => registration.OwningContext, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static registration => registration.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new ExtensibilityCatalogDto(
            CoreExtensibilityCatalog.SchemaVersion,
            generatedAt,
            CoreExtensibilityCatalog.StableCoreObjects,
            CoreExtensibilityCatalog.ConfigurableLayers,
            CoreExtensibilityCatalog.GovernedFoundations,
            registrations)
        {
            Capabilities = Validate(
                _capabilities.SelectMany(provider => provider.GetCapabilities().Select(item => (item, provider.GetType().Name))),
                "catalog capability", static item => item.CapabilityId, static item => item.Owner).ToArray()
        };
    }

    private static IEnumerable<T> Validate<T>(IEnumerable<(T Item, string Source)> entries,
        string kind, Func<T, string> id, Func<T, string> owner)
    {
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (item, source) in entries.OrderBy(entry => id(entry.Item), StringComparer.OrdinalIgnoreCase)
            .ThenBy(static entry => entry.Source, StringComparer.Ordinal)
            .ThenBy(entry => owner(entry.Item), StringComparer.Ordinal)
            .ThenBy(entry => id(entry.Item), StringComparer.Ordinal))
        {
            var key = id(item);
            var module = owner(item);
            ExtensionDiagnostics.Validate(key, module, source);
            var identity = $"{source}/{module}";
            if (!owners.TryAdd(key, identity))
                throw ExtensionDiagnostics.Conflict(kind, key, owners[key], identity);
            yield return item;
        }
    }
}
