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

    /// <summary>
    /// The surfaces that read every switchable capability, for comparing a declaration against.
    /// </summary>
    public const FeatureCapabilitySurfaces AllSurfaces =
        FeatureCapabilitySurfaces.BrowserWorkstation | FeatureCapabilitySurfaces.WpfWorkstation;

    /// <summary>
    /// Names the surfaces that honour a capability switch, in a stable order, for API and tool
    /// consumers. Empty when no surface reads it.
    /// </summary>
    public static IReadOnlyList<string> DescribeEnforcingSurfaces(FeatureCapabilityDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        var surfaces = new List<string>(2);
        if (descriptor.EnforcedBy.HasFlag(FeatureCapabilitySurfaces.BrowserWorkstation))
        {
            surfaces.Add(nameof(FeatureCapabilitySurfaces.BrowserWorkstation));
        }

        if (descriptor.EnforcedBy.HasFlag(FeatureCapabilitySurfaces.WpfWorkstation))
        {
            surfaces.Add(nameof(FeatureCapabilitySurfaces.WpfWorkstation));
        }

        return surfaces;
    }

    /// <summary>
    /// Explains what switching a capability off would fail to change, or null when every
    /// workstation surface honours it. Permanent capabilities cannot be switched off, so they have
    /// no gap to explain.
    /// </summary>
    public static string? DescribeEnforcementGap(FeatureCapabilityDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        if (descriptor.IsPermanent)
        {
            return null;
        }

        return (descriptor.EnforcedBy & AllSurfaces) switch
        {
            FeatureCapabilitySurfaces.None =>
                "No workstation surface reads this switch yet, so turning it off changes nothing.",
            FeatureCapabilitySurfaces.BrowserWorkstation =>
                "Only the browser workstation reads this switch; the desktop workstation ignores it.",
            FeatureCapabilitySurfaces.WpfWorkstation =>
                "Only the desktop workstation reads this switch; the browser workstation ignores it.",
            _ => null
        };
    }
}
