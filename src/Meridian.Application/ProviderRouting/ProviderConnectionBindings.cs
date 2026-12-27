using Meridian.Contracts.Api;
using Meridian.Core.Config;
using Meridian.ProviderSdk;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// The bindings retained for one connection, with what removing each would do. The host's default
/// source is not listed: it is worked out from other settings, so there is no binding to remove.
/// </summary>
internal static class ProviderConnectionBindings
{
    public static ProviderConnectionBindingDto[] Describe(
        AppConfig cfg, ProviderConnectionConfig connection, IReadOnlyDictionary<string, ProviderConnectionConfig> visible)
        => Of(cfg, connection).Select(binding =>
        {
            var refusal = RemovalRefusal(binding);
            return new ProviderConnectionBindingDto(
                binding.BindingId,
                binding.Capability.ToString(),
                binding.Enabled,
                binding.Priority,
                Limit(binding),
                binding.Notes,
                CanRemove: refusal is null,
                RemoveNote: refusal ?? RemovalEffect(cfg, binding, visible));
        }).ToArray();

    public static IEnumerable<ProviderBindingConfig> Of(AppConfig cfg, ProviderConnectionConfig connection)
        => (ProviderRoutingConfigExtensions.GetSection(cfg).Bindings ?? [])
            .Where(binding => string.Equals(binding.ConnectionId, connection.ConnectionId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Setup does not add order bindings, and removing one could strand an open order.</summary>
    public static string? RemovalRefusal(ProviderBindingConfig binding)
        => ProviderConnectionCapabilitySupport.IsInstructionCapability(binding.Capability)
            || binding.Capability is ProviderCapabilityKind.OrderPreview or ProviderCapabilityKind.OrderStatus
            ? "This binding is part of order handling, so it is not removed here. Open orders may depend on it."
            : null;

    private static string RemovalEffect(
        AppConfig cfg, ProviderBindingConfig binding, IReadOnlyDictionary<string, ProviderConnectionConfig> visible)
    {
        // Compared by reference: identical records are still separate bindings.
        var section = ProviderRoutingConfigExtensions.GetSection(cfg);
        var kept = (section.Bindings ?? []).Where(other => !ReferenceEquals(other, binding)).ToArray();
        var after = ProviderRoutingConfigExtensions.GetEffectiveBindings(cfg with { ProviderConnections = section with { Bindings = kept } });
        // A turned-off binding still holds the host default back, so this comes before that case.
        if (after.Any(other => other.Capability == binding.Capability) && !kept.Any(other => other.Capability == binding.Capability))
            return "The host's default data source serves this capability again.";
        if (!binding.Enabled)
            return "This binding is turned off, so removing it changes no routing.";

        var others = after.Where(other => other.Enabled && other.Capability == binding.Capability
                && visible.TryGetValue(other.ConnectionId, out var owner) && owner.Enabled
                && ProviderBindingAccounts.RefusalFor(other, owner) is null)
            .Select(other => visible[other.ConnectionId].DisplayName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var backups = binding.FailoverConnectionIds is { Length: > 0 } ? " The backups listed on this binding go with it." : string.Empty;
        return (others.Length == 0
            ? "Nothing else is bound for this capability, so requests for it will find no connection."
            : $"Requests it served can go only to what is still bound for this capability: {string.Join(", ", others)}.") + backups;
    }

    private static string? Limit(ProviderBindingConfig binding)
    {
        var target = binding.Target ?? new ProviderBindingTarget();
        (string Name, string? Value)[] parts =
        [
            ("workspace", target.Workspace),
            ("fund", target.FundProfileId),
            ("entity", target.EntityId?.ToString()),
            ("sleeve", target.SleeveId?.ToString()),
            ("vehicle", target.VehicleId?.ToString()),
            ("fund account", target.AccountId?.ToString()),
            ("external account", ProviderBindingAccounts.Named(binding))
        ];
        var limits = parts.Where(static part => !string.IsNullOrWhiteSpace(part.Value)).Select(static part => $"{part.Name} {part.Value}").ToArray();
        return limits.Length == 0 ? null : string.Join(", ", limits);
    }
}
