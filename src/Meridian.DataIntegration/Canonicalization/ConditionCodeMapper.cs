using System.Collections.Frozen;
using System.Text.Json;
using Meridian.Core.Logging;
using Meridian.Contracts.Domain.Enums;
using Meridian.FSharp.Canonicalization;
using Serilog;

namespace Meridian.DataIntegration.Canonicalization;

/// <summary>
/// Maps provider-specific raw trade condition codes to canonical <see cref="CanonicalTradeCondition"/> values.
/// Loaded from <c>config/condition-codes.json</c> at startup.
/// Thread-safe after initialization (uses frozen dictionary).
/// </summary>
public sealed class ConditionCodeMapper
{
    private readonly ILogger _log = LoggingSetup.ForContext<ConditionCodeMapper>();

    /// <summary>
    /// Lookup: (PROVIDER, rawCode) -> CanonicalTradeCondition.
    /// Frozen after load for zero-allocation reads on the hot path.
    /// </summary>
    private readonly FrozenDictionary<(string Provider, string RawCode), CanonicalTradeCondition> _map;

    /// <summary>
    /// Version of the mapping table (from the JSON file).
    /// </summary>
    public int Version { get; }

    private ConditionCodeMapper(
        FrozenDictionary<(string Provider, string RawCode), CanonicalTradeCondition> map,
        int version)
    {
        _map = map;
        Version = version;
    }

    internal bool Matches(ConditionCodeMapper other) => ReferenceEquals(this, other) ||
        (Version == other.Version && _map.Count == other._map.Count &&
            _map.All(pair => other._map.TryGetValue(pair.Key, out var value) && value == pair.Value));

    /// <summary>
    /// Loads the condition code mapping from a JSON file.
    /// </summary>
    public static ConditionCodeMapper LoadFromFile(string path)
    {
        if (!File.Exists(path))
        {
            Log.Warning("Condition code mapping file not found at {Path}, using empty mappings", path);
            return new ConditionCodeMapper(
                FrozenDictionary<(string, string), CanonicalTradeCondition>.Empty, 0);
        }

        var json = File.ReadAllText(path);
        return LoadFromJson(json);
    }

    /// <summary>
    /// Loads the condition code mapping from a JSON string.
    /// </summary>
    public static ConditionCodeMapper LoadFromJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var version = root.TryGetProperty("version", out var vProp) ? vProp.GetInt32() : 0;
        var dict = new Dictionary<(string, string), CanonicalTradeCondition>();

        if (root.TryGetProperty("mappings", out var mappings))
        {
            foreach (var providerProp in mappings.EnumerateObject())
            {
                var provider = ConditionCodeRules.NormalizeProvider(providerProp.Name);
                foreach (var codeProp in providerProp.Value.EnumerateObject())
                {
                    var rawCode = codeProp.Name;
                    var canonicalName = codeProp.Value.GetString();
                    if (canonicalName is not null &&
                        ConditionCodeRules.TryParseCanonicalCondition(canonicalName, out var canonical))
                    {
                        dict[(provider, rawCode)] = canonical;
                    }
                }
            }
        }

        return new ConditionCodeMapper(dict.ToFrozenDictionary(), version);
    }

    /// <summary>
    /// Maps raw provider condition codes to canonical conditions.
    /// Returns both the canonical and raw arrays for auditability.
    /// </summary>
    /// <param name="provider">Provider name (e.g., "ALPACA", "POLYGON").</param>
    /// <param name="rawConditions">Raw condition codes from the provider.</param>
    /// <returns>Tuple of canonical conditions and the original raw conditions.</returns>
    public (CanonicalTradeCondition[] Canonical, string[] Raw) MapConditions(
        string provider, string[]? rawConditions) => MapConditions(provider, rawConditions, null);

    /// <summary>
    /// Use the trade's consolidated tape when it resolves an ambiguous condition.
    /// In particular, Alpaca B means average price on CTA and bunched trade on UTP.
    /// Without tape evidence the shared table leaves B unresolved.
    /// </summary>
    public (CanonicalTradeCondition[] Canonical, string[] Raw) MapConditions(
        string provider, string[]? rawConditions, string? tape)
    {
        if (rawConditions is null or { Length: 0 })
            return ([], []);

        var canonical = ConditionCodeRules.MapConditions(_map, provider, rawConditions);
        if (tape is "A" or "B" or "C" && string.Equals(provider, "ALPACA", StringComparison.OrdinalIgnoreCase))
        {
            var scope = tape switch { "A" => "ALPACA:A", "B" => "ALPACA:B", _ => "ALPACA:C" };
            for (var i = 0; i < rawConditions.Length; i++)
            {
                if (rawConditions[i] is { } code && _map.TryGetValue((scope, code), out var mapped))
                    canonical[i] = mapped;
            }
        }
        return (canonical, rawConditions);
    }

    /// <summary>
    /// Tries to map a single raw condition code to its canonical equivalent.
    /// </summary>
    public CanonicalTradeCondition MapSingle(string provider, string rawCode)
    {
        return ConditionCodeRules.MapSingle(_map, provider, rawCode);
    }

    /// <summary>
    /// Gets the total number of mappings loaded.
    /// </summary>
    public int MappingCount => _map.Count;

    /// <summary>
    /// Determines whether any of the canonical conditions indicate a trading halt.
    /// This includes LULD pauses, circuit breaker halts, regulatory halts, and IPO halts.
    /// </summary>
    /// <param name="conditions">Canonical conditions to check.</param>
    /// <returns>True if any condition represents a halt state.</returns>
    public static bool ContainsHaltCondition(CanonicalTradeCondition[] conditions)
    {
        return ConditionCodeRules.ContainsHaltCondition(conditions);
    }

    /// <summary>
    /// Determines whether a single canonical condition represents a trading halt.
    /// </summary>
    public static bool IsHaltCondition(CanonicalTradeCondition condition)
    {
        return ConditionCodeRules.IsHaltCondition(condition);
    }

    /// <summary>
    /// Determines whether a canonical condition indicates trading has resumed after a halt.
    /// </summary>
    public static bool IsResumedCondition(CanonicalTradeCondition condition)
    {
        return ConditionCodeRules.IsResumedCondition(condition);
    }
}
