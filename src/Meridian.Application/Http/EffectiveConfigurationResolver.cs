using Meridian.Application.Config;
using Meridian.Core.Config;

namespace Meridian.Application.UI;

/// <summary>
/// The configuration layers the host resolves at startup, in the order they are applied.
/// </summary>
/// <param name="Saved">The configuration file as saved.</param>
/// <param name="AfterOverlay">The saved file merged with its environment overlay file, if one exists.</param>
/// <param name="Effective">The overlay result with recognized <c>MDC_*</c> environment overrides applied.</param>
/// <param name="OverlayFileName">The overlay file's name, or null when no overlay applies.</param>
public sealed record EffectiveConfigurationLayers(
    AppConfig Saved,
    AppConfig AfterOverlay,
    AppConfig Effective,
    string? OverlayFileName);

/// <summary>
/// Resolves the configuration value the host uses, rather than the saved file value. Applies the
/// same overlay and environment-override rules as <see cref="ConfigurationPipeline"/> stages 2 and 3.
/// Credential resolution and self-healing are not applied: credentials are redacted in every
/// projection, and self-healing fixes are reported by startup diagnostics instead.
/// </summary>
public static class EffectiveConfigurationResolver
{
    /// <exception cref="InvalidDataException">The environment overlay file cannot be read.</exception>
    /// <exception cref="Meridian.Core.Exceptions.ConfigurationException">
    /// A recognized environment variable carries a value the host would refuse at startup.
    /// </exception>
    public static EffectiveConfigurationLayers Resolve(
        AppConfig saved,
        string configPath,
        ConfigEnvironmentOverride environmentOverride)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentNullException.ThrowIfNull(environmentOverride);

        var overlayPath = ConfigurationResolutionRules.ResolveEnvironmentOverlayPath(configPath);
        var afterOverlay = overlayPath is null
            ? saved
            : ConfigurationResolutionRules.MergeConfigs(saved, ConfigStore.LoadConfig(overlayPath));
        var effective = environmentOverride.ApplyOverrides(afterOverlay);
        return new EffectiveConfigurationLayers(
            saved,
            afterOverlay,
            effective,
            overlayPath is null ? null : Path.GetFileName(overlayPath));
    }
}
