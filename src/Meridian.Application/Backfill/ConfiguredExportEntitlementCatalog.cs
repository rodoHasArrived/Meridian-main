using Meridian.Core.Config;
using Meridian.ProviderSdk;
using Meridian.Storage.Export;
using Serilog;

namespace Meridian.Application.Backfill;

/// <summary>
/// Exposes the usage rights operators already declare for acquisition routing to the export boundary:
/// <c>Backfill.SourceDeclarations</c> for built-in providers and each declarative connector instance's
/// <c>permittedUses</c>. Configuration is read on every snapshot, so a changed declaration applies to the
/// next export. A declaration never widens: unreadable use names are dropped, repeated declarations for
/// one provider keep only the uses they share, and a configuration that cannot be read yields no
/// declarations at all.
/// </summary>
public sealed class ConfiguredExportEntitlementCatalog : IExportEntitlementCatalog
{
    private readonly Func<BackfillConfig?> _config;
    private readonly ILogger _log;

    /// <param name="config">Reads the current backfill configuration.</param>
    /// <param name="log">Logger.</param>
    public ConfiguredExportEntitlementCatalog(
        Func<BackfillConfig?> config,
        ILogger? log = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _log = log ?? Log.ForContext<ConfiguredExportEntitlementCatalog>();
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, ExportSourceEntitlement> GetSnapshot()
    {
        var snapshot = new Dictionary<string, ExportSourceEntitlement>(StringComparer.OrdinalIgnoreCase);
        BackfillConfig? config;
        try
        {
            config = _config();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Backfill configuration could not be read; every export source is treated as undeclared");
            return snapshot;
        }

        foreach (var declaration in config?.SourceDeclarations ?? [])
        {
            if (declaration?.ProviderId is not { } id || string.IsNullOrWhiteSpace(id) || declaration.PermittedUses is null)
                continue;
            Add(snapshot, new(id.Trim(), ParseUses(declaration.PermittedUses), "source-declaration"));
        }

        // Retained data remains subject to its declaration even when acquisition is disabled
        // or the connector definition can no longer be loaded.
        foreach (var instance in config?.DeclarativeConnectors ?? [])
        {
            if (instance?.InstanceId is not { } id || string.IsNullOrWhiteSpace(id) || instance.PermittedUses is null)
                continue;
            Add(snapshot, new(id.Trim(), ParseUses(instance.PermittedUses), "declarative-connector"));
        }

        return snapshot;
    }

    private static HistoricalDataUse[] ParseUses(IEnumerable<string?> values)
        => values
            .Select(static v => string.IsNullOrWhiteSpace(v) || char.IsAsciiDigit(v.Trim()[0]) ? null : HistoricalSourceResolver.ParseUse(v))
            .Where(static u => u is not null)
            .Select(static u => u!.Value)
            .Distinct()
            .ToArray();

    private static void Add(Dictionary<string, ExportSourceEntitlement> snapshot, ExportSourceEntitlement entitlement)
    {
        if (snapshot.TryGetValue(entitlement.SourceId, out var existing) && existing.PermittedUses is { } previous)
        {
            // Two declarations for one provider: keep only what both permit.
            snapshot[entitlement.SourceId] = entitlement with
            {
                PermittedUses = previous.Intersect(entitlement.PermittedUses ?? []).ToArray()
            };
            return;
        }

        snapshot[entitlement.SourceId] = entitlement;
    }
}
