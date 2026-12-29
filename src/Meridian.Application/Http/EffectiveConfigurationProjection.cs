using System.Collections;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using Meridian.Contracts.Configuration;
using Meridian.Core.Config;

namespace Meridian.Application.UI;

/// <summary>A setting's displayed value, provenance and activation impact.</summary>
public sealed record EffectiveConfigurationEntry(string Key, string Value, string Source, ConfigurationChangeImpact Impact)
{
    /// <summary>
    /// The value from the layer below that this entry's source replaced, when it differs and is not
    /// sensitive. Null when nothing was overridden or the replaced value is redacted.
    /// </summary>
    public string? OverriddenValue { get; init; }
}

/// <summary>Projects declared configuration settings without traversing operator-defined keys or values.</summary>
public static class EffectiveConfigurationProjection
{
    private const int MaxExpandedArrayItems = 25;
    private const string Redacted = "[set]";

    /// <summary>The overlay-file source label for <paramref name="overlayFileName"/>.</summary>
    public static string OverlaySource(string overlayFileName) => "overlay:" + overlayFileName;

    /// <summary>
    /// Projects the value the host resolves from the saved file, its environment overlay, and
    /// environment overrides. Each entry reports the layer that supplied its value and, when that
    /// layer changed a non-sensitive value, the value it replaced.
    /// </summary>
    public static IReadOnlyList<EffectiveConfigurationEntry> Build(
        EffectiveConfigurationLayers layers,
        IReadOnlyList<EnvironmentOverrideInfo> environmentVariables)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(environmentVariables);

        var effective = Project(layers.Effective);
        var afterOverlay = ReferenceEquals(layers.AfterOverlay, layers.Effective) ? effective : Project(layers.AfterOverlay);
        var saved = ReferenceEquals(layers.Saved, layers.AfterOverlay) ? afterOverlay : Project(layers.Saved);
        var defaults = Project(new AppConfig());
        var overrides = SetOverrides(environmentVariables);
        var entries = new List<EffectiveConfigurationEntry>(effective.Count);
        foreach (var (path, display) in effective.OrderBy(static field => field.Key, StringComparer.Ordinal))
        {
            var matchedOverride = MatchOverride(overrides, path);
            var belowEnvironment = afterOverlay.GetValueOrDefault(path);
            var savedValue = saved.GetValueOrDefault(path);
            string source;
            string? replaced = null;
            if (matchedOverride is not null)
            {
                source = $"env:{matchedOverride.EnvironmentVariable}";
                if (!matchedOverride.IsSensitive && belowEnvironment is not null && belowEnvironment != display)
                    replaced = belowEnvironment;
            }
            else if (layers.OverlayFileName is not null && savedValue != display)
            {
                source = OverlaySource(layers.OverlayFileName);
                replaced = savedValue;
            }
            else
            {
                source = defaults.GetValueOrDefault(path) == display ? "default" : "config";
            }

            var value = matchedOverride?.IsSensitive == true && display != "null" ? Redacted : display;
            entries.Add(new(path, value, source, ConfigStore.GetSettingImpact(path))
            {
                OverriddenValue = replaced is null or Redacted ? null : replaced
            });
        }

        return entries;
    }

    private static (EnvironmentOverrideInfo Variable, string Path)[] SetOverrides(
        IReadOnlyList<EnvironmentOverrideInfo> environmentVariables)
        => environmentVariables
            .Where(static variable => variable.IsSet)
            .Select(static variable => (Variable: variable, Path: variable.ConfigPath.Replace(':', '.')))
            .ToArray();

    private static EnvironmentOverrideInfo? MatchOverride((EnvironmentOverrideInfo Variable, string Path)[] overrides, string path)
        => overrides.FirstOrDefault(candidate =>
            path.Equals(candidate.Path, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(candidate.Path + ".", StringComparison.OrdinalIgnoreCase)).Variable;

    /// <summary>Projects a single configuration without layer information.</summary>
    public static IReadOnlyList<EffectiveConfigurationEntry> Build(
        AppConfig config,
        IReadOnlyList<EnvironmentOverrideInfo> environmentVariables)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(environmentVariables);

        var current = Project(config);
        var defaults = Project(new AppConfig());
        var overrides = environmentVariables
            .Where(static variable => variable.IsSet)
            .Select(static variable => (Variable: variable, Path: variable.ConfigPath.Replace(':', '.')))
            .ToArray();
        var entries = new List<EffectiveConfigurationEntry>(current.Count);
        foreach (var (path, display) in current.OrderBy(static field => field.Key, StringComparer.Ordinal))
        {
            var matchedOverride = overrides.FirstOrDefault(candidate =>
                path.Equals(candidate.Path, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(candidate.Path + ".", StringComparison.OrdinalIgnoreCase)).Variable;
            var source = matchedOverride is not null ? $"env:{matchedOverride.EnvironmentVariable}"
                : defaults.GetValueOrDefault(path) == display ? "default" : "config";
            var value = matchedOverride?.IsSensitive == true && display != "null" ? Redacted : display;
            entries.Add(new(path, value, source, ConfigStore.GetSettingImpact(path)));
        }

        return entries;
    }

    private static Dictionary<string, string> Project(AppConfig config)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        Project(config, typeof(AppConfig), "", fields);
        return fields;
    }

    private static void Project(object? value, Type declaredType, string path, Dictionary<string, string> fields)
    {
        if (path == "symbols")
        {
            fields.Add("symbols.count", Count(((Array?)value)?.Length ?? 0));
            return;
        }

        if (value is null)
        {
            fields.Add(path, "null");
            return;
        }

        var type = Nullable.GetUnderlyingType(declaredType) ?? declaredType;
        if (type == typeof(string))
        {
            // The endpoint owns its compatibility fields. Additional text may include credentials
            // even when stored under names such as "baseUrl", "notes" or "description".
            fields.Add(path, string.IsNullOrEmpty((string)value) ? "[empty]" : Redacted);
            return;
        }

        if (type.IsPrimitive || type.IsEnum || type == typeof(decimal) || type == typeof(DateOnly)
            || type == typeof(TimeOnly) || type == typeof(DateTime) || type == typeof(DateTimeOffset)
            || type == typeof(TimeSpan))
        {
            fields.Add(path, value is bool boolean ? (boolean ? "true" : "false")
                : Convert.ToString(value, CultureInfo.InvariantCulture)!);
            return;
        }

        var contract = AppConfigJsonOptions.Write.GetTypeInfo(type);
        switch (contract.Kind)
        {
            case JsonTypeInfoKind.Object:
                foreach (var property in contract.Properties)
                {
                    if (property.IsExtensionData || property.Get is null)
                        continue;

                    var field = property.Get(value);
                    if (property.ShouldSerialize is { } shouldSerialize && !shouldSerialize(value, field))
                        continue;

                    var fieldPath = path.Length == 0 ? property.Name : path + "." + property.Name;
                    if (SensitiveValueMasker.IsSensitiveProperty(property.Name))
                        fields.Add(fieldPath, field is null ? "null" : Redacted);
                    else
                        Project(field, property.PropertyType, fieldPath, fields);
                }
                break;

            case JsonTypeInfoKind.Dictionary when value is ICollection map:
                fields.Add(path + ".count", Count(map.Count));
                break;

            case JsonTypeInfoKind.Enumerable when value is IList list && contract.ElementType is { } elementType:
                if (list.Count == 0 || list.Count > MaxExpandedArrayItems)
                {
                    fields.Add(path + ".count", Count(list.Count));
                    break;
                }

                for (var i = 0; i < list.Count; i++)
                    Project(list[i], elementType, path + "." + Count(i), fields);
                break;

            default:
                fields.Add(path, Redacted);
                break;
        }
    }

    private static string Count(int count) => count.ToString(CultureInfo.InvariantCulture);
}
