using System.Collections.ObjectModel;
using Meridian.Contracts.StrategyEngine;
using Meridian.Core.Diagnostics;

namespace Meridian.Strategies.Services;

/// <summary>Validates the host's in-process strategy definitions once at composition.</summary>
public sealed class StrategyEngineRegistry
{
    private readonly IReadOnlyList<StrategyEngineDefinition> _definitions;

    public StrategyEngineRegistry(
        StrategyDesignService strategyDesignService,
        IEnumerable<IStrategyEngineDefinitionProvider>? providers = null)
    {
        ArgumentNullException.ThrowIfNull(strategyDesignService);
        var registrations = providers?.ToArray() ?? [];
        if (registrations.Length == 0)
        {
            // Standalone tools and existing callers without a DI container.
            registrations =
            [
                new CoveredCallStrategyDefinitionProvider(),
                new SmaStrategyDefinitionProvider(),
                new DesignerStrategyDefinitionProvider(strategyDesignService)
            ];
        }

        var entries = registrations
            .SelectMany(provider => provider.GetDefinitions()
                .Select(definition => (Definition: definition, Provider: provider.GetType().FullName ?? provider.GetType().Name)))
            .OrderBy(static item => item.Definition.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static item => item.Definition.StrategyId, StringComparer.Ordinal)
            .ThenBy(static item => item.Definition.Version, StringComparer.Ordinal)
            .ThenBy(static item => item.Provider, StringComparer.Ordinal)
            .ThenBy(static item => item.Definition.Owner, StringComparer.Ordinal)
            .ToArray();

        var versions = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (definition, provider) in entries)
        {
            ExtensionDiagnostics.Validate(definition.StrategyId, definition.Owner, provider, definition.Version, requiresVersion: true);
            if (!versions.TryGetValue(definition.StrategyId, out var owners))
                versions[definition.StrategyId] = owners = new(StringComparer.OrdinalIgnoreCase);

            var source = $"{provider}/{definition.Owner}";
            if (!owners.TryAdd(definition.Version, source))
                throw ExtensionDiagnostics.Conflict("strategy ID/version", $"{definition.StrategyId}/{definition.Version}",
                    owners[definition.Version], source);
        }

        _definitions = Array.AsReadOnly(entries.Select(static item => Snapshot(item.Definition)).ToArray());
    }

    // A provider may build the description from mutable lists. Freeze the input of
    // validation for this exact revision, including nested field and value lists.
    private static StrategyEngineDefinition Snapshot(StrategyEngineDefinition definition) => definition with
    {
        SupportedModes = Array.AsReadOnly(definition.SupportedModes.ToArray()),
        AssetUniverse = Array.AsReadOnly(definition.AssetUniverse.ToArray()),
        RequiredDataInputs = Array.AsReadOnly(definition.RequiredDataInputs.Select(static dependency => dependency with
        {
            RequiredFields = dependency.RequiredFields is null ? null : Array.AsReadOnly(dependency.RequiredFields.ToArray())
        }).ToArray()),
        ParameterSchema = Array.AsReadOnly(definition.ParameterSchema.Select(static parameter => parameter with
        {
            AllowedValues = parameter.AllowedValues is null ? null : Array.AsReadOnly(parameter.AllowedValues.ToArray())
        }).ToArray()),
        UiMetadata = CopyMetadata(definition.UiMetadata),
        Extensions = CopyMetadata(definition.Extensions)
    };

    private static IReadOnlyDictionary<string, string>? CopyMetadata(IReadOnlyDictionary<string, string>? values)
        => values is null ? null : new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(values, (values as Dictionary<string, string>)?.Comparer));

    public IReadOnlyList<StrategyEngineDefinition> GetDefinitions() => _definitions;

    /// <summary>Versions are opaque. Browsing selects the first display entry, never an inferred latest version.</summary>
    public StrategyEngineDefinition? Browse(string strategyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(strategyId);
        return _definitions.FirstOrDefault(definition =>
            string.Equals(definition.StrategyId, strategyId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Run validation must supply both identifiers and cannot fall back to discovery.</summary>
    public StrategyEngineDefinition? GetExact(string strategyId, string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(strategyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        return _definitions.FirstOrDefault(definition =>
            string.Equals(definition.StrategyId, strategyId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(definition.Version, version, StringComparison.OrdinalIgnoreCase));
    }

    public StrategyEngineDefinition? GetDefinition(string strategyId, string? version = null)
        => string.IsNullOrWhiteSpace(version) ? Browse(strategyId) : GetExact(strategyId, version);
}
