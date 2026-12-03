using Meridian.Core.Config;
using Meridian.Contracts.Api;
using Meridian.ProviderSdk;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// CRUD service for provider bindings and policy previews.
/// </summary>
public sealed class ProviderBindingService
{
    private readonly UI.ConfigStore _store;

    public ProviderBindingService(UI.ConfigStore store)
    {
        _store = store;
    }

    public Task<IReadOnlyList<ProviderBindingDto>> GetBindingsAsync(CancellationToken ct = default)
    {
        var bindings = (ProviderRoutingConfigExtensions.GetSection(_store.Load()).Bindings ?? Array.Empty<ProviderBindingConfig>())
            .Select(ProviderRoutingMapper.ToDto)
            .ToArray();
        return Task.FromResult<IReadOnlyList<ProviderBindingDto>>(bindings);
    }

    /// <summary>Reads bindings and their retained connection ownership from one configuration snapshot.</summary>
    public Task<IReadOnlyList<ProviderBindingDto>> GetBindingsForTenantAsync(string tenantId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ct.ThrowIfCancellationRequested();
        var section = ProviderRoutingConfigExtensions.GetSection(_store.Load());
        var ids = (section.Connections ?? []).GroupBy(connection => connection.ConnectionId, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.Single()).Where(connection => connection.TenantId == tenantId.Trim())
            .Select(connection => connection.ConnectionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bindings = (section.Bindings ?? []).Where(binding => ids.Contains(binding.ConnectionId))
            .Select(ProviderRoutingMapper.ToDto)
            .Select(binding => binding with { FailoverConnectionIds = binding.FailoverConnectionIds.Where(ids.Contains).ToArray() }).ToArray();
        return Task.FromResult<IReadOnlyList<ProviderBindingDto>>(bindings);
    }

    public async Task<ProviderBindingDto> UpsertAsync(UpdateProviderBindingRequest request, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Capability);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ConnectionId);

        return await _store.UpdateRequiredAsync(cfg =>
        {
            var section = ProviderRoutingConfigExtensions.GetSection(cfg);
            var bindings = (section.Bindings ?? Array.Empty<ProviderBindingConfig>()).ToList();

            var bindingId = string.IsNullOrWhiteSpace(request.BindingId)
                ? Guid.NewGuid().ToString("N")
                : request.BindingId;
            var capability = ProviderRoutingMapper.ParseRequiredEnum<ProviderCapabilityKind>(request.Capability);
            ProviderSafetyMode? safetyOverride = string.IsNullOrWhiteSpace(request.SafetyModeOverride)
                ? null
                : ProviderRoutingMapper.ParseRequiredEnum<ProviderSafetyMode>(request.SafetyModeOverride);
            if (safetyOverride is ProviderSafetyMode requestedOverride)
            {
                var policyMode = ResolvePolicyMode(section, capability);
                if (!ProviderSafetyModes.IsOverrideAllowed(capability, policyMode, requestedOverride))
                {
                    throw new ArgumentException(
                        $"Safety override '{requestedOverride}' would relax policy mode '{policyMode}' for account capability '{capability}'. " +
                        "Bindings may only tighten account-capability safety policies.",
                        nameof(request));
                }
            }

            var next = new ProviderBindingConfig(
                BindingId: bindingId,
                Capability: capability,
                ConnectionId: request.ConnectionId,
                Target: ProviderRoutingMapper.ToBindingTarget(request.Target),
                Priority: request.Priority,
                Enabled: request.Enabled,
                FailoverConnectionIds: request.FailoverConnectionIds,
                SafetyModeOverride: safetyOverride,
                Notes: request.Notes);

            var existingIndex = bindings.FindIndex(b => string.Equals(b.BindingId, bindingId, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
                bindings[existingIndex] = next;
            else
                bindings.Add(next);

            return (cfg with
            {
                ProviderConnections = section with
                {
                    Bindings = bindings.ToArray()
                }
            }, ProviderRoutingMapper.ToDto(next));
        }, ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string bindingId, CancellationToken ct = default)
    {
        return await _store.UpdateRequiredAsync(cfg =>
        {
            var section = ProviderRoutingConfigExtensions.GetSection(cfg);
            var bindings = (section.Bindings ?? Array.Empty<ProviderBindingConfig>()).ToList();
            var removed = bindings.RemoveAll(b => string.Equals(b.BindingId, bindingId, StringComparison.OrdinalIgnoreCase)) > 0;
            if (!removed)
                return (cfg, false);

            return (cfg with
            {
                ProviderConnections = section with
                {
                    Bindings = bindings.ToArray()
                }
            }, true);
        }, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<ProviderPolicyDto>> GetPoliciesAsync(CancellationToken ct = default)
    {
        var cfg = _store.Load();
        var policies = ProviderRoutingConfigExtensions.GetEffectivePolicies(cfg)
            .Select(ProviderRoutingMapper.ToDto)
            .ToArray();
        return Task.FromResult<IReadOnlyList<ProviderPolicyDto>>(policies);
    }

    private static ProviderSafetyMode ResolvePolicyMode(ProviderConnectionsConfig section, ProviderCapabilityKind capability)
    {
        // Compare against the strictest configured policy for the capability, falling back to the default.
        var configured = (section.Policies ?? []).Where(policy => policy.Capability == capability).ToArray();
        return configured.Length > 0
            ? configured.Select(static policy => policy.SafetyMode).MaxBy(ProviderSafetyModes.Strictness)
            : ProviderSafetyPolicy.DefaultFor(capability).Mode;
    }
}
