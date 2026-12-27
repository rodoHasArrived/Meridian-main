using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Integrity;
using Meridian.Core.Config;

namespace Meridian.Application.UI;

/// <summary>Host-lifetime pending state shared by stores for the same file. Retains hashes, never values.</summary>
internal sealed class ConfigurationChangeTracker
{
    private const string CapabilityOverridesPath = "featureCapabilities.overrides";
    private static readonly ConcurrentDictionary<string, ConfigurationChangeTracker> Trackers =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly object _gate = new();
    private Dictionary<string, string>? _baseline;
    private ConfigurationChangeStatus _status = new(ConfigurationChangeImpact.Live, [], [], null);

    internal static ConfigurationChangeTracker ForPath(string path) => Trackers.GetOrAdd(Path.GetFullPath(path), _ => new());

    internal ConfigurationChangeStatus Status
    {
        get { lock (_gate) return _status; }
    }

    internal void Record(
        AppConfig previous, AppConfig next, IReadOnlyList<ConfigurationApplyEntry>? applied = null,
        ConfigurationRevision? revision = null)
    {
        var before = Fingerprints(previous);
        var after = Fingerprints(next);
        var appliedByPath = applied?
            .GroupBy(entry => entry.Path, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        lock (_gate)
        {
            _baseline ??= before;
            var changes = Diff(before, after)
                .Select(change => appliedByPath?.TryGetValue(change.Path, out var entry) == true
                    ? change with { Impact = ImpactAfterApply(change.Impact, entry.Kind) }
                    : change)
                .ToList();
            if (appliedByPath is not null)
            {
                // A confirmed runtime apply is the host's new baseline for that path, so it is not pending.
                foreach (var (path, entry) in appliedByPath)
                {
                    if (!ConfigurationRevisionJournal.HasTakenEffect(entry.Kind))
                        continue;
                    if (after.TryGetValue(path, out var hash))
                        _baseline[path] = hash;
                    else
                        _baseline.Remove(path);
                }
            }

            // Live changes have no pending activation. Reverting to the host baseline clears pending state.
            var pending = Diff(_baseline, after).Where(change => change.Impact != ConfigurationChangeImpact.Live).ToArray();
            var summary = applied is { Count: > 0 } ? new ConfigurationApplySummary(applied, DateTimeOffset.UtcNow) : null;
            _status = new(changes.Count == 0 ? ConfigurationChangeImpact.Live : changes.Max(change => change.Impact),
                changes, pending, DateTimeOffset.UtcNow, LastApply: summary, Revision: revision);
        }
    }

    /// <summary>Flattened setting paths whose values differ; values themselves are never retained.</summary>
    internal static IReadOnlyList<string> ChangedPaths(AppConfig previous, AppConfig next)
        => Changes(previous, next).Select(change => change.Path).ToArray();

    internal static IReadOnlyList<ConfigurationFieldChange> Changes(AppConfig previous, AppConfig next)
        => Diff(Fingerprints(previous), Fingerprints(next));

    internal static IReadOnlyList<ConfigurationFieldChange> CollectorChanges(AppConfig previous, AppConfig next)
        => Diff(CollectorFingerprints(previous.DataSources), CollectorFingerprints(next.DataSources));

    private static Dictionary<string, string> CollectorFingerprints(DataSourcesConfig? settings)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        Flatten(JsonSerializer.SerializeToNode(settings, AppConfigJsonOptions.Write), "dataSources", fields);
        return fields;
    }

    private static ConfigurationChangeImpact ImpactAfterApply(ConfigurationChangeImpact impact, ConfigurationApplyKind kind)
        => kind switch
        {
            ConfigurationApplyKind.AppliedLive or ConfigurationApplyKind.NoRuntimeEffect => ConfigurationChangeImpact.Live,
            ConfigurationApplyKind.ProviderReconfigured => ConfigurationChangeImpact.ReconnectProvider,
            _ => impact
        };

    internal static ConfigurationChangeImpact Classify(string path)
    {
        var root = path.Split('.')[0];
        if (root.Equals("Symbols", StringComparison.OrdinalIgnoreCase))
            return ConfigurationChangeImpact.Live;
        if (path.Equals("Alpaca.Feed", StringComparison.OrdinalIgnoreCase))
            return ConfigurationChangeImpact.RestartHost;
        if (root.Equals("DataSource", StringComparison.OrdinalIgnoreCase)
            || root.Equals("Alpaca", StringComparison.OrdinalIgnoreCase)
            || root.Equals("IB", StringComparison.OrdinalIgnoreCase)
            || root.Equals("Polygon", StringComparison.OrdinalIgnoreCase))
            return ConfigurationChangeImpact.ReconnectProvider;
        // A reconnect alone does not rebuild backfill services, routing engines or mapping registries.
        // Until a runtime callback confirms those changes, conservatively require a host restart.
        return ConfigurationChangeImpact.RestartHost;
    }

    private static List<ConfigurationFieldChange> Diff(Dictionary<string, string> before, Dictionary<string, string> after)
        => before.Keys.Union(after.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Where(path => before.GetValueOrDefault(path) != after.GetValueOrDefault(path))
            .Select(path => new ConfigurationFieldChange(path, Classify(path))).ToList();

    private static Dictionary<string, string> Fingerprints(AppConfig config)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        // A first provider edit can materialize the complete section. Compare the
        // adapter defaults that already apply so unchanged pacing does not require restart.
        var document = (JsonObject)JsonSerializer.SerializeToNode(WithBackfillDefaults(config), AppConfigJsonOptions.Write)!;
        document.Remove("featureCapabilities");
        Flatten(document, "", fields);
        fields[CapabilityOverridesPath] = HashCapabilityOverrides(config.FeatureCapabilities);
        return fields;
    }

    private static AppConfig WithBackfillDefaults(AppConfig config)
    {
        var backfill = config.Backfill ?? new BackfillConfig();
        var providers = backfill.Providers ?? new BackfillProvidersConfig();
        var alphaVantage = providers.AlphaVantage ?? new AlphaVantageConfig(Enabled: false);
        var openFigi = providers.OpenFigi ?? new OpenFigiConfig();
        return config with
        {
            Backfill = backfill with
            {
                Providers = providers with
                {
                    Alpaca = providers.Alpaca ?? new(Feed: string.Empty),
                    Yahoo = providers.Yahoo ?? new(),
                    Nasdaq = providers.Nasdaq ?? new(),
                    Stooq = providers.Stooq ?? new(),
                    Tiingo = providers.Tiingo ?? new(),
                    Polygon = providers.Polygon ?? new(),
                    AlphaVantage = alphaVantage with { TierId = alphaVantage.TierId ?? "free" },
                    Finnhub = providers.Finnhub ?? new(),
                    Synthetic = providers.Synthetic ?? new(),
                    TwelveData = providers.TwelveData ?? new(),
                    OpenFigi = openFigi with
                    {
                        RateLimitPerMinute = openFigi.RateLimitPerMinute ??
                            (openFigi.TierId == "authenticated" ? BackfillProviderCatalog.OpenFigiAuthenticatedPerMinute : BackfillProviderCatalog.OpenFigiPerMinute)
                    }
                }
            }
        };
    }

    private static void Flatten(JsonNode? node, string path, Dictionary<string, string> fields)
    {
        // The provider override map accepts arbitrary keys. Report its typed container, not
        // operator-controlled values masquerading as setting paths in the status contract.
        if (path.Equals("dataSources.symbolMappings.providerResolutionModes", StringComparison.OrdinalIgnoreCase))
        {
            fields[path] = Sha256Digest.ComputeUtf8(node?.ToJsonString() ?? "null");
        }
        else if (node is JsonObject obj && obj.Count > 0)
        {
            foreach (var (key, value) in obj)
                Flatten(value, path.Length == 0 ? key : path + "." + key, fields);
        }
        else if (node is JsonArray array && array.Count > 0)
        {
            for (var index = 0; index < array.Count; index++)
                Flatten(array[index], path + "." + index, fields);
        }
        else
            fields[path] = Sha256Digest.ComputeUtf8(node?.ToJsonString() ?? "null");
    }

    internal void RecordFeatureCapabilities(AppConfig previous, AppConfig next)
    {
        var before = HashCapabilityOverrides(previous.FeatureCapabilities);
        var after = HashCapabilityOverrides(next.FeatureCapabilities);
        var change = new ConfigurationFieldChange(CapabilityOverridesPath, ConfigurationChangeImpact.RestartHost);
        var changes = before == after ? Array.Empty<ConfigurationFieldChange>() : [change];
        lock (_gate)
        {
            _baseline ??= Fingerprints(previous);
            var pending = _status.PendingChanges.Where(entry => entry.Path != CapabilityOverridesPath).ToList();
            if (_baseline[CapabilityOverridesPath] != after)
                pending.Add(change);
            _status = new(changes.Length == 0 ? ConfigurationChangeImpact.Live : change.Impact,
                changes, pending, DateTimeOffset.UtcNow);
        }
    }

    private static string HashCapabilityOverrides(FeatureCapabilityOptions? options)
        => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(options, AppConfigJsonOptions.Write));
}
