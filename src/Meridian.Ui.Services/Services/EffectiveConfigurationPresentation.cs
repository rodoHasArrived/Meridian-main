using Meridian.Contracts.Configuration;

namespace Meridian.Ui.Services.Services;

/// <summary>Where an effective setting's value came from.</summary>
public enum EffectiveConfigurationSourceKind : byte
{
    Default,
    ConfigFile,
    OverlayFile,
    EnvironmentVariable,
    Unknown
}

/// <summary>A source annotation split into a label and, when it names one, the file or variable.</summary>
public sealed record EffectiveConfigurationSourceDescription(
    EffectiveConfigurationSourceKind Kind,
    string Label,
    string? Origin);

/// <summary>One display row of the effective-configuration table.</summary>
public sealed record EffectiveConfigurationRow(
    string Key,
    string Section,
    string Value,
    string? OverriddenValue,
    EffectiveConfigurationSourceKind SourceKind,
    string SourceLabel,
    string? SourceOrigin,
    string? SourceNote,
    string ImpactLabel,
    bool IsPending)
{
    /// <summary>"Replaces X" when an override replaced a non-sensitive value; otherwise empty.</summary>
    public string ReplacedText => OverriddenValue is null ? string.Empty : $"Replaces {OverriddenValue}";
}

/// <summary>
/// Client-neutral projection of <c>GET /api/config/effective</c>. The browser workstation applies the
/// same labels and rules in <c>settings-effective-configuration.tsx</c>; keep the two aligned.
/// </summary>
public static class EffectiveConfigurationPresentation
{
    public const string EnvironmentOverrideNote =
        "Edits to this field save to the file but don't take effect while this variable is set.";

    public static EffectiveConfigurationSourceDescription DescribeSource(string? source)
    {
        if (string.IsNullOrEmpty(source))
            return new(EffectiveConfigurationSourceKind.Unknown, "Unknown", null);
        if (source == "default")
            return new(EffectiveConfigurationSourceKind.Default, "Default", null);
        if (source == "config")
            return new(EffectiveConfigurationSourceKind.ConfigFile, "Config file", null);
        if (source.StartsWith("env:", StringComparison.Ordinal))
            return new(EffectiveConfigurationSourceKind.EnvironmentVariable, "Environment variable", source["env:".Length..]);
        if (source.StartsWith("overlay:", StringComparison.Ordinal))
            return new(EffectiveConfigurationSourceKind.OverlayFile, "Overlay file", source["overlay:".Length..]);
        return new(EffectiveConfigurationSourceKind.Unknown, source, null);
    }

    public static string ImpactLabel(ConfigurationChangeImpact impact) => impact switch
    {
        ConfigurationChangeImpact.Live => "Live",
        ConfigurationChangeImpact.ReconnectProvider => "Provider reconnect",
        ConfigurationChangeImpact.RestartHost => "Host restart",
        _ => impact.ToString()
    };

    /// <summary>The top-level configuration section a setting belongs to.</summary>
    public static string SectionOf(string key)
    {
        var dot = key.IndexOf('.', StringComparison.Ordinal);
        return dot > 0 ? key[..dot] : key;
    }

    /// <summary>True when a saved-but-not-applied change covers this setting path, in either direction.</summary>
    public static bool IsPendingPath(string path, IEnumerable<string> pendingPaths)
    {
        ArgumentNullException.ThrowIfNull(pendingPaths);
        foreach (var candidate in pendingPaths)
        {
            if (string.IsNullOrEmpty(candidate))
                continue;
            if (path.Equals(candidate, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(candidate + ".", StringComparison.OrdinalIgnoreCase)
                || candidate.StartsWith(path + ".", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Builds rows filtered by setting, value, or source text and ordered by section then setting.
    /// Values are passed through unchanged: the host has already redacted credentials.
    /// </summary>
    public static IReadOnlyList<EffectiveConfigurationRow> BuildRows(
        EffectiveConfigurationResponseDto response,
        IReadOnlyCollection<string> pendingPaths,
        string? search)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(pendingPaths);
        var needle = search?.Trim() ?? string.Empty;
        return response.Entries
            .Where(entry => needle.Length == 0
                || entry.Key.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.Value.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.Source.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => SectionOf(entry.Key), StringComparer.Ordinal)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry =>
            {
                var source = DescribeSource(entry.Source);
                return new EffectiveConfigurationRow(
                    entry.Key,
                    SectionOf(entry.Key),
                    entry.Value,
                    entry.OverriddenValue,
                    source.Kind,
                    source.Label,
                    source.Origin,
                    source.Kind == EffectiveConfigurationSourceKind.EnvironmentVariable ? EnvironmentOverrideNote : null,
                    ImpactLabel(entry.Impact),
                    IsPendingPath(entry.Key, pendingPaths));
            })
            .ToArray();
    }

    /// <summary>"N of M settings · K overridden outside the saved file · overlay FILE".</summary>
    public static string Summary(EffectiveConfigurationResponseDto response, int visibleCount)
    {
        ArgumentNullException.ThrowIfNull(response);
        var overridden = response.Entries.Count(entry =>
            entry.Source.StartsWith("env:", StringComparison.Ordinal)
            || entry.Source.StartsWith("overlay:", StringComparison.Ordinal));
        var text = $"{visibleCount} of {response.Entries.Count} settings";
        if (overridden > 0)
            text += $" · {overridden} overridden outside the saved file";
        if (!string.IsNullOrEmpty(response.OverlayFile))
            text += $" · overlay {response.OverlayFile}";
        return text;
    }
}
