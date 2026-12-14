namespace Meridian.Contracts.Configuration;

/// <summary>
/// One setting as the host resolves it. <see cref="Source"/> is <c>default</c>, <c>config</c>,
/// <c>overlay:FILE_NAME</c>, or <c>env:VARIABLE</c>. Credentials and free-form text arrive as
/// <c>[set]</c> or <c>[empty]</c>, and <see cref="OverriddenValue"/> is never reported for them.
/// </summary>
public sealed record EffectiveConfigurationEntryDto(
    string Key,
    string Value,
    string Source,
    ConfigurationChangeImpact Impact,
    string? OverriddenValue = null);

/// <summary>A recognized environment variable that is set; its value is never echoed.</summary>
public sealed record EffectiveConfigurationEnvironmentOverrideDto(
    string EnvVar,
    string ConfigPath,
    bool IsSensitive);

/// <summary>Response of <c>GET /api/config/effective</c>, shared by the browser and desktop clients.</summary>
public sealed record EffectiveConfigurationResponseDto(
    DateTimeOffset Timestamp,
    string? OverlayFile,
    IReadOnlyList<EffectiveConfigurationEntryDto> Entries,
    IReadOnlyList<EffectiveConfigurationEnvironmentOverrideDto> EnvironmentOverrides);
