namespace Meridian.Core.Config;

/// <summary>
/// Where a feature capability's resolved state came from.
/// </summary>
public enum FeatureCapabilityStateSource
{
    /// <summary>No configured override applies; the declared default is in force.</summary>
    Default,

    /// <summary>A configured override decides the state.</summary>
    Override,

    /// <summary>The capability is permanent and stays enabled whatever is configured.</summary>
    Permanent
}

/// <summary>
/// The resolved state of one declared feature capability.
/// </summary>
/// <param name="Descriptor">The declared capability.</param>
/// <param name="IsEnabled">Whether the capability is enabled after applying overrides.</param>
/// <param name="Source">Which rule decided <paramref name="IsEnabled"/>.</param>
/// <param name="IsOverridden">Whether configuration holds an override for this key.</param>
/// <param name="IsOverrideIgnored">
/// Whether configuration holds an override that disagrees with the resolved state, which happens
/// only when a permanent capability is configured off.
/// </param>
public sealed record FeatureCapabilityResolution(
    FeatureCapabilityDescriptor Descriptor,
    bool IsEnabled,
    FeatureCapabilityStateSource Source,
    bool IsOverridden,
    bool IsOverrideIgnored);

/// <summary>
/// A configured override whose key matches no declared capability. It changes nothing at
/// runtime, usually because the capability was renamed or removed, or the key was mistyped.
/// </summary>
public sealed record FeatureCapabilityUnrecognizedOverride(
    string CapabilityKey,
    bool ConfiguredValue);

/// <summary>
/// The single rule for turning declared capabilities and configured overrides into enablement.
/// Both the workstation API and the desktop capability gate resolve through this type so the two
/// surfaces cannot disagree about whether a capability is on.
/// </summary>
public static class FeatureCapabilityResolver
{
    /// <summary>
    /// Normalizes configured overrides: keys are trimmed and compared case-insensitively, blank
    /// keys are dropped, and when two keys differ only by case or surrounding space the first one
    /// wins.
    /// </summary>
    public static Dictionary<string, bool> NormalizeOverrides(IEnumerable<KeyValuePair<string, bool>>? overrides)
    {
        var normalized = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (overrides is null)
        {
            return normalized;
        }

        foreach (var (key, value) in overrides)
        {
            var normalizedKey = key?.Trim();
            if (string.IsNullOrEmpty(normalizedKey))
            {
                continue;
            }

            normalized.TryAdd(normalizedKey, value);
        }

        return normalized;
    }

    /// <summary>
    /// Resolves one declared capability against normalized overrides.
    /// </summary>
    public static FeatureCapabilityResolution Resolve(
        FeatureCapabilityDescriptor descriptor,
        IReadOnlyDictionary<string, bool> overrides)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(overrides);

        var isOverridden = overrides.TryGetValue(descriptor.CapabilityKey, out var overrideValue);
        if (descriptor.IsPermanent)
        {
            return new FeatureCapabilityResolution(
                descriptor,
                IsEnabled: true,
                FeatureCapabilityStateSource.Permanent,
                isOverridden,
                IsOverrideIgnored: isOverridden && !overrideValue);
        }

        return isOverridden
            ? new FeatureCapabilityResolution(descriptor, overrideValue, FeatureCapabilityStateSource.Override, true, false)
            : new FeatureCapabilityResolution(descriptor, descriptor.DefaultEnabled, FeatureCapabilityStateSource.Default, false, false);
    }

    /// <summary>
    /// Resolves whether a key is enabled. An undeclared key is enabled only when configuration
    /// explicitly turns it on.
    /// </summary>
    public static bool IsEnabled(
        string key,
        FeatureCapabilityDescriptor? descriptor,
        IReadOnlyDictionary<string, bool> overrides)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        if (descriptor is not null)
        {
            return Resolve(descriptor, overrides).IsEnabled;
        }

        return overrides.TryGetValue(key.Trim(), out var overrideValue) && overrideValue;
    }

    /// <summary>
    /// Lists configured overrides that match no declared capability, ordered by key.
    /// </summary>
    public static IReadOnlyList<FeatureCapabilityUnrecognizedOverride> FindUnrecognizedOverrides(
        IEnumerable<FeatureCapabilityDescriptor> descriptors,
        IReadOnlyDictionary<string, bool> overrides)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        ArgumentNullException.ThrowIfNull(overrides);

        var declared = new HashSet<string>(
            descriptors.Select(static descriptor => descriptor.CapabilityKey),
            StringComparer.OrdinalIgnoreCase);

        return overrides
            .Where(entry => !declared.Contains(entry.Key))
            .OrderBy(static entry => entry.Key, StringComparer.OrdinalIgnoreCase)
            .Select(static entry => new FeatureCapabilityUnrecognizedOverride(entry.Key, entry.Value))
            .ToArray();
    }
}
