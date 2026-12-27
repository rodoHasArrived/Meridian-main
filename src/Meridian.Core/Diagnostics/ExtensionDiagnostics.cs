using Meridian.Contracts.Extensibility;

namespace Meridian.Core.Diagnostics;

/// <summary>
/// Checks shared by explicit, in-process registrations. The caller owns matching,
/// version semantics, capabilities and whether a definition may be shared.
/// </summary>
public static class ExtensionDiagnostics
{
    public static void Validate(string id, string owner, string source, string? version = null, bool requiresVersion = false)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException($"Extension from '{source}' requires an ID (owner '{owner}').");
        if (id.AsSpan().Trim().Length != id.Length)
            throw new InvalidOperationException($"Extension ID '{id}' from '{source}' must not contain surrounding whitespace (owner '{owner}').");
        if (string.IsNullOrWhiteSpace(owner))
            throw new InvalidOperationException($"Extension '{id}' from '{source}' requires an owner.");
        if (requiresVersion && string.IsNullOrWhiteSpace(version))
            throw new InvalidOperationException($"Extension '{id}' owned by '{owner}' from '{source}' requires a version.");
        if (version is not null && version.AsSpan().Trim().Length != version.Length)
            throw new InvalidOperationException($"Extension '{id}' owned by '{owner}' from '{source}' has surrounding whitespace in its version.");
    }

    /// <summary>Only stable, public capability names belong here. Do not pass configuration values.</summary>
    public static ExtensionCapabilityDto Describe(string id, string owner, bool enabled,
        params (string Id, bool Present)[] prerequisites)
    {
        Validate(id, owner, nameof(ExtensionCapabilityDto));
        if (!enabled)
            return new(id, owner, ExtensionCapabilityState.Disabled, "capability-disabled", []);

        var missing = prerequisites.Where(static item => !item.Present).Select(static item => item.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        return missing.Length == 0
            ? new(id, owner, ExtensionCapabilityState.Available, "registered", [])
            : new(id, owner, ExtensionCapabilityState.Blocked, "missing-prerequisite", missing);
    }

    public static InvalidOperationException Conflict(string kind, string key, string first, string second)
    {
        if (StringComparer.Ordinal.Compare(first, second) > 0)
            (first, second) = (second, first);

        return new InvalidOperationException($"Conflicting {kind} '{key}' from '{first}' and '{second}'.");
    }
}
