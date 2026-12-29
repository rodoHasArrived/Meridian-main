using System.Collections.Concurrent;
using System.IO;
using Meridian.Core.Config;
using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.DataIntegration.Credentials;
using Meridian.Infrastructure;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.ProviderSdk;
using Microsoft.Extensions.Logging;
using ProviderCapabilityDescriptor = Meridian.ProviderSdk.ProviderCapabilityDescriptor;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// Relationship-aware capability router.
/// </summary>
public sealed class ProviderRoutingService : ICapabilityRouter
{
    private readonly UI.ConfigStore _store;
    private readonly IProviderConnectionHealthSource _healthSource;
    private readonly IProviderFamilyCatalogService _catalog;
    private readonly KernelObservabilityService _kernelObservability;
    private readonly ConcurrentQueue<ProviderRouteResult> _history = new();
    private readonly object _snapshotSync = new();
    private volatile ProviderRoutingSnapshot? _snapshot;

    public ProviderRoutingService(
        UI.ConfigStore store,
        IProviderConnectionHealthSource healthSource,
        IProviderFamilyCatalogService catalog,
        KernelObservabilityService? kernelObservability = null)
    {
        _store = store;
        _healthSource = healthSource;
        _catalog = catalog;
        _kernelObservability = kernelObservability ?? new KernelObservabilityService();
    }

    public ValueTask<ProviderRouteResult> RouteAsync(ProviderRouteContext context, CancellationToken ct = default)
        => RouteCoreAsync(context, null, ct);

    /// <summary>Routes using only connections retained for the authorized tenant.</summary>
    public ValueTask<ProviderRouteResult> RouteForTenantAsync(ProviderRouteContext context, string tenantId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return RouteCoreAsync(context, tenantId.Trim(), ct);
    }

    /// <summary>Evaluates a cloned, restricted config without publishing a runtime snapshot or route history.</summary>
    public ValueTask<ProviderRouteResult> PreviewForTenantAsync(ProviderRouteContext context, string tenantId,
        ProviderRoutingProposedConfig proposed, CancellationToken ct = default)
    {
        var config = ProviderRoutingPreviewConfig.ApplyBindings(_store.LoadRequired(), tenantId, proposed);
        return RouteCoreAsync(context, tenantId, ct, config);
    }

    private async ValueTask<ProviderRouteResult> RouteCoreAsync(ProviderRouteContext context, string? tenantId, CancellationToken ct,
        AppConfig? proposedConfig = null)
    {
        var executionScope = _kernelObservability.BeginExecution(context);
        var snapshot = proposedConfig is not null
            ? ProviderRoutingSnapshot.Build(proposedConfig, ProviderRoutingSnapshotStamp.ForPath(_store.ConfigPath))
            : tenantId is null ? GetSnapshot() :
                ProviderRoutingSnapshot.Build(_store.Load(), ProviderRoutingSnapshotStamp.ForPath(_store.ConfigPath));
        var connections = tenantId is null ? snapshot.ConnectionsById : snapshot.ConnectionsById
            .Where(pair => pair.Value.TenantId == tenantId).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var bindings = snapshot.GetBindings(context.Capability);
        if (tenantId is not null)
            bindings = bindings.Where(binding => connections.ContainsKey(binding.ConnectionId)).ToArray();
        var policy = snapshot.GetPolicy(context.Capability);

        var candidates = new List<(ProviderRouteDecision Decision, int BindingScopeRank, int BindingPriority)>();
        var routeAccount = new ProviderRouteAccount();
        var skipped = new List<string>();
        var healthCache = new Dictionary<string, ProviderConnectionHealthSnapshot>(StringComparer.OrdinalIgnoreCase);
        // Account identifiers are compared exactly everywhere, so this cache does too.
        var accountHealthCache = new Dictionary<(string ConnectionId, string Account), ProviderConnectionHealthSnapshot>();
        var adapterCache = new Dictionary<string, IProviderFamilyAdapter?>(StringComparer.OrdinalIgnoreCase);

        async ValueTask<ProviderConnectionHealthSnapshot> GetHealthAsync(ProviderConnectionConfig connection, string? account)
        {
            // One account's failed read never ranks another account of the same connection.
            if (tenantId is not null && account is not null)
            {
                if (accountHealthCache.TryGetValue((connection.ConnectionId, account), out var cachedAccountHealth))
                    return cachedAccountHealth;
                return accountHealthCache[(connection.ConnectionId, account)] = await _healthSource
                    .GetAccountHealthAsync(connection.ConnectionId, connection.ProviderFamilyId, account, ct).ConfigureAwait(false);
            }

            if (healthCache.TryGetValue(connection.ConnectionId, out var cachedHealth))
                return cachedHealth;

            // Tenant routes never rank by another owner's family-wide health telemetry.
            var health = tenantId is null
                ? await _healthSource.GetHealthAsync(connection.ConnectionId, connection.ProviderFamilyId, ct).ConfigureAwait(false)
                : await _healthSource.GetConnectionHealthAsync(connection.ConnectionId, connection.ProviderFamilyId, ct).ConfigureAwait(false);

            healthCache[connection.ConnectionId] = health;
            return health;
        }

        IProviderFamilyAdapter? GetAdapter(string providerFamilyId)
        {
            if (adapterCache.TryGetValue(providerFamilyId, out var cachedAdapter))
                return cachedAdapter;

            var adapter = _catalog.GetFamily(providerFamilyId);
            adapterCache[providerFamilyId] = adapter;
            return adapter;
        }

        foreach (var binding in bindings)
        {
            var scopeRank = (binding.Target ?? new ProviderBindingTarget()).GetMatchScore(context);
            if (scopeRank < 0)
                continue;

            if (!connections.TryGetValue(binding.ConnectionId, out var connection))
            {
                skipped.Add(snapshot.AmbiguousConnectionIds.Contains(binding.ConnectionId)
                    ? $"Binding '{binding.BindingId}' references ambiguous connection '{binding.ConnectionId}' that is configured more than once."
                    : $"Binding '{binding.BindingId}' references missing connection '{binding.ConnectionId}'.");
                routeAccount.Consider(binding, scopeRank, skipped[^1]);
                continue;
            }

            var connectionScopeRank = (connection.Scope ?? new ProviderConnectionScope()).GetMatchScore(context);
            var bindingScopeRank = Math.Max(scopeRank, connectionScopeRank);
            void Refuse(string reason)
            {
                skipped.Add(reason);
                // A connection scoped to other work does not match this route, so its account is not the route's.
                if (connectionScopeRank >= 0)
                    routeAccount.Consider(binding, bindingScopeRank, reason);
            }

            if (!connection.Enabled)
            {
                Refuse($"Connection '{connection.ConnectionId}' is disabled.");
                continue;
            }

            var account = ProviderBindingAccounts.Named(binding);
            if (ProviderBindingAccounts.RefusalFor(binding, connection) is { } accountRefusal)
            {
                Refuse($"Binding '{binding.BindingId}' is skipped: {accountRefusal}");
                continue;
            }

            if (connectionScopeRank < 0)
            {
                skipped.Add($"Connection '{connection.ConnectionId}' scope does not match the requested route.");
                continue;
            }

            if (!AllowsTemplateScope(connection, context, policy, tenantId))
            {
                // A template for other work does not match this route. One for this work that still refuses it does.
                if (account is not null && string.Equals(connection.SetupTemplate?.AllowedScope, context.Workspace, StringComparison.OrdinalIgnoreCase))
                    Refuse($"Binding '{binding.BindingId}' is skipped: the setup template of connection '{connection.ConnectionId}' does not allow this route.");
                continue;
            }

            var adapter = GetAdapter(connection.ProviderFamilyId);
            var support = ProviderConnectionCapabilitySupport.Evaluate(connection, adapter, context.Capability);
            if (!support.IsSupported)
            {
                // A read-only connection is named as such; "does not support" would send the operator
                // looking for a missing adapter when the connection's own mode is the refusal.
                // A capability the family's declarations or the connection's type rule out carries its
                // own reason too, so the operator sees which of the two refused it.
                Refuse(support.Basis is ProviderCapabilitySupportBasis.RefusedByConnectionMode
                        or ProviderCapabilitySupportBasis.NotSupported
                    ? support.Reason!
                    : $"Provider family '{connection.ProviderFamilyId}' does not support capability '{context.Capability}'.");
                continue;
            }

            routeAccount.Consider(binding, bindingScopeRank, null);
            var health = await GetHealthAsync(connection, account).ConfigureAwait(false);
            // A binding may tighten the policy mode; for account capabilities it may never relax it.
            // Legacy configuration saved before that rule existed is ignored here rather than honoured.
            string? ignoredOverride = null;
            var effectivePolicy = policy;
            if (binding.SafetyModeOverride is ProviderSafetyMode safetyOverride)
            {
                if (ProviderSafetyModes.IsOverrideAllowed(context.Capability, policy.Mode, safetyOverride))
                    effectivePolicy = policy with { Mode = safetyOverride };
                else
                    ignoredOverride = $"Ignored binding safety override '{safetyOverride}' because it would relax policy mode '{policy.Mode}' for account capability '{context.Capability}'.";
            }

            var reasons = new List<string>
            {
                $"Matched binding '{binding.BindingId}'.",
                $"Matched scope rank {bindingScopeRank}.",
                health.IsHealthy
                    ? $"Health status is {health.Status}."
                    : $"Health status is degraded: {health.Status}."
            };
            if (ignoredOverride is not null)
                reasons.Add(ignoredOverride);

            var fallbackConnectionIds = ResolveFallbacks(binding, connection, connections, effectivePolicy, skipped);
            fallbackConnectionIds = fallbackConnectionIds.Where(id => !connections.TryGetValue(id, out var fallback) ||
                AllowsTemplateScope(fallback, context, effectivePolicy, tenantId)).ToArray();
            var fallbackScopeRanks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (tenantId is not null || effectivePolicy.Mode == ProviderSafetyMode.SameInstitutionOnly)
            {
                // Each fallback must match the requested route by its own scope; the primary's
                // scope match never vouches for another account's or fund's connection.
                fallbackConnectionIds = fallbackConnectionIds.Where(id =>
                {
                    if (!connections.TryGetValue(id, out var fallback))
                        return false;
                    var fallbackScopeRank = (fallback.Scope ?? new ProviderConnectionScope()).GetMatchScore(context);
                    if (fallbackScopeRank >= 0)
                    {
                        fallbackScopeRanks[id] = fallbackScopeRank;
                        return true;
                    }
                    skipped.Add($"Fallback connection '{fallback.ConnectionId}' scope does not match the requested route.");
                    return false;
                }).ToArray();
            }
            var policyGate = DeterminePolicyGate(context, connection, binding, effectivePolicy);

            candidates.Add((new ProviderRouteDecision(
                ConnectionId: connection.ConnectionId,
                ProviderFamilyId: connection.ProviderFamilyId,
                Capability: context.Capability,
                SafetyMode: effectivePolicy.Mode,
                ScopeRank: bindingScopeRank,
                Priority: binding.Priority,
                IsHealthy: health.IsHealthy,
                ReasonCodes: reasons,
                FallbackConnectionIds: fallbackConnectionIds,
                PolicyGate: policyGate)
            { ExternalAccountId = account }, bindingScopeRank, binding.Priority));

            foreach (var fallbackConnectionId in fallbackConnectionIds)
            {
                if (!connections.TryGetValue(fallbackConnectionId, out var fallbackConnection))
                {
                    skipped.Add($"Fallback connection '{fallbackConnectionId}' is missing.");
                    continue;
                }

                if (!fallbackConnection.Enabled)
                {
                    skipped.Add($"Fallback connection '{fallbackConnectionId}' is disabled.");
                    continue;
                }

                var fallbackSupport = ProviderConnectionCapabilitySupport.Evaluate(
                    fallbackConnection, GetAdapter(fallbackConnection.ProviderFamilyId), context.Capability);
                if (!fallbackSupport.IsSupported)
                {
                    skipped.Add(fallbackSupport.Basis is ProviderCapabilitySupportBasis.RefusedByConnectionMode
                        ? $"Fallback: {fallbackSupport.Reason}"
                        : $"Fallback connection '{fallbackConnectionId}' does not support capability '{context.Capability}'.");
                    continue;
                }

                var fallbackHealth = await GetHealthAsync(fallbackConnection, account).ConfigureAwait(false);

                candidates.Add((new ProviderRouteDecision(
                    ConnectionId: fallbackConnection.ConnectionId,
                    ProviderFamilyId: fallbackConnection.ProviderFamilyId,
                    Capability: context.Capability,
                    SafetyMode: effectivePolicy.Mode,
                    // A tenant fallback ranks by its own scope match, never above the primary it backs up.
                    ScopeRank: fallbackScopeRanks.TryGetValue(fallbackConnectionId, out var ownScopeRank)
                        ? Math.Max(scopeRank, Math.Min(connectionScopeRank, ownScopeRank))
                        : bindingScopeRank,
                    Priority: binding.Priority + 1,
                    IsHealthy: fallbackHealth.IsHealthy,
                    ReasonCodes:
                    [
                        $"Fallback candidate for binding '{binding.BindingId}'.",
                        $"Primary connection is '{connection.ConnectionId}'.",
                        fallbackHealth.IsHealthy
                            ? $"Health status is {fallbackHealth.Status}."
                            : $"Health status is degraded: {fallbackHealth.Status}."
                    ],
                    FallbackConnectionIds: Array.Empty<string>(),
                    PolicyGate: DeterminePolicyGate(context, fallbackConnection, binding, effectivePolicy),
                    FailoverForConnectionId: connection.ConnectionId)
                { ExternalAccountId = account }, bindingScopeRank, binding.Priority));
            }
        }

        var orderedCandidates = candidates
            .Select(candidate => routeAccount.Apply(candidate.Decision, candidate.BindingScopeRank, candidate.BindingPriority))
            .OrderByDescending(c => c.ScopeRank)
            .ThenBy(c => c.Priority)
            .ThenByDescending(c => c.IsHealthy)
            .ToList();

        ProviderRouteDecision? selected = null;
        string? resultGate = null;
        var requiresManualApproval = false;

        foreach (var candidate in orderedCandidates)
        {
            // Never a substitute, and its own refusal must not hide why the route's account was refused.
            if (candidate.IsForAnotherAccount)
                continue;

            // A same-institution backup stands in for an unhealthy primary only. While the primary is
            // healthy it is never selected, even when the primary is refused for another reason.
            if (ProviderRouteEligibility.IsStandbyForHealthyPrimary(candidate, orderedCandidates))
                continue;

            if (!candidate.IsHealthy && ProviderSafetyModes.AllowsAutomaticFailover(candidate.SafetyMode))
            {
                var fallback = orderedCandidates.FirstOrDefault(other =>
                    candidate.FallbackConnectionIds.Contains(other.ConnectionId, StringComparer.OrdinalIgnoreCase) &&
                    // Two bindings can share a connection and name different accounts. A backup never changes the account.
                    string.Equals(other.ExternalAccountId, candidate.ExternalAccountId, StringComparison.Ordinal) &&
                    // Under SameInstitutionOnly only the backup evaluated against this primary counts;
                    // another binding's candidate for the same connection id was never compared with it.
                    (candidate.SafetyMode != ProviderSafetyMode.SameInstitutionOnly ||
                        string.Equals(other.FailoverForConnectionId, candidate.ConnectionId, StringComparison.OrdinalIgnoreCase)) &&
                    ProviderRouteEligibility.IsSelectable(other, requireHealthy: true));

                if (fallback is not null)
                {
                    selected = fallback with
                    {
                        ReasonCodes = fallback.ReasonCodes.Concat(new[] { $"Selected as failover for '{candidate.ConnectionId}'." }).ToArray()
                    };
                    resultGate = null;
                    requiresManualApproval = false;
                    break;
                }
            }

            var eligibilityGate = ProviderRouteEligibility.GetBlockReason(candidate, allowManualApproval: true);
            if (eligibilityGate is not null)
            {
                resultGate = eligibilityGate;
                if (candidate.SafetyMode == ProviderSafetyMode.ManualApprovalRequired)
                    requiresManualApproval = true;

                continue;
            }

            resultGate = null;
            requiresManualApproval = false;
            if (candidate.SafetyMode == ProviderSafetyMode.ManualApprovalRequired)
            {
                requiresManualApproval = true;
                resultGate = $"Capability '{candidate.Capability}' requires manual approval before routing.";
            }

            selected = candidate;
            break;
        }

        if (selected is null && orderedCandidates.Count == 0 && policy.RequireExplicitBinding)
        {
            resultGate = $"Capability '{context.Capability}' requires an explicit scoped binding.";
        }

        if (selected is null && routeAccount.Refusal is { } refusal)
            resultGate = $"{refusal} {ProviderRouteAccount.NoSubstitute}";
        else if (selected is null && resultGate is not null && orderedCandidates.Any(static candidate => candidate.IsForAnotherAccount))
            resultGate = $"{resultGate} {ProviderRouteAccount.NoSubstitute}";

        var result = new ProviderRouteResult(
            Context: context,
            SelectedDecision: selected,
            Candidates: orderedCandidates,
            SkippedCandidates: skipped,
            RequiresManualApproval: requiresManualApproval,
            PolicyGate: resultGate);

        if (tenantId is null)
        {
            _history.Enqueue(result);
            while (_history.Count > 50 && _history.TryDequeue(out _))
            { }
            _kernelObservability.RecordResult(context, result, healthCache, executionScope);
        }

        return result;
    }

    public IReadOnlyList<ProviderRouteResult> GetRouteHistory() => _history.ToArray();

    private ProviderRoutingSnapshot GetSnapshot()
    {
        var stamp = ProviderRoutingSnapshotStamp.ForPath(_store.ConfigPath);
        var cached = _snapshot;
        if (cached is not null && cached.Stamp.Equals(stamp))
            return cached;

        lock (_snapshotSync)
        {
            cached = _snapshot;
            if (cached is not null && cached.Stamp.Equals(stamp))
                return cached;

            var cfg = _store.Load();
            cached = ProviderRoutingSnapshot.Build(cfg, stamp);
            _snapshot = cached;
            return cached;
        }
    }

    private static string? DeterminePolicyGate(
        ProviderRouteContext context,
        ProviderConnectionConfig connection,
        ProviderBindingConfig binding,
        ProviderSafetyPolicy policy)
    {
        var strictAccountCapability = ProviderSafetyModes.IsAccountCapability(policy.Capability);

        if (policy.RequireExplicitBinding && strictAccountCapability && context.AccountId is not null && binding.Target?.AccountId is null)
            return $"Capability '{policy.Capability}' requires an account-scoped binding.";

        if ((policy.RequireProductionReady || context.RequireProductionReady) && !connection.ProductionReady)
            return $"Connection '{connection.ConnectionId}' is not production ready.";

        return null;
    }

    private static bool AllowsTemplateScope(ProviderConnectionConfig connection, ProviderRouteContext context, ProviderSafetyPolicy policy, string? tenantId)
        => connection.SetupTemplate?.AllowedScope switch
        {
            null => true,
            _ when tenantId is null => false,
            "Research" => string.Equals(context.Workspace, "research", StringComparison.OrdinalIgnoreCase) &&
                !context.RequireProductionReady && !policy.RequireProductionReady,
            "Trading" => string.Equals(context.Workspace, "trading", StringComparison.OrdinalIgnoreCase),
            "Data" => string.Equals(context.Workspace, "data", StringComparison.OrdinalIgnoreCase),
            _ => true
        };

    private static IReadOnlyList<string> ResolveFallbacks(
        ProviderBindingConfig binding,
        ProviderConnectionConfig primary,
        IReadOnlyDictionary<string, ProviderConnectionConfig> connections,
        ProviderSafetyPolicy policy,
        List<string> skipped)
    {
        // Health-aware failover activates any listed backup. SameInstitutionOnly activates only a
        // backup that reaches the same account at the same stated institution in the same
        // environment. Every other mode activates none. The rule is shared with the institution view.
        var fallbacks = new List<string>();
        foreach (var evaluation in ProviderFailoverEligibility.Evaluate(binding, primary, connections, policy))
        {
            if (evaluation.IsEligible)
                fallbacks.Add(evaluation.BackupConnectionId);
            else if (evaluation.IsInstitutionRefusal)
                skipped.Add($"Same-institution failover refused: {evaluation.Reason}");
            else if (evaluation.Outcome is ProviderBackupOutcome.BackupAccountUnavailable)
                skipped.Add($"Failover refused: {evaluation.Reason}");
        }

        return fallbacks;
    }

    private readonly record struct ProviderRoutingSnapshotStamp(bool Exists, long Length, DateTime LastWriteUtc)
    {
        public static ProviderRoutingSnapshotStamp ForPath(string configPath)
        {
            if (!File.Exists(configPath))
                return new ProviderRoutingSnapshotStamp(false, 0, DateTime.MinValue);

            var file = new FileInfo(configPath);
            return new ProviderRoutingSnapshotStamp(
                Exists: true,
                Length: file.Length,
                LastWriteUtc: file.LastWriteTimeUtc);
        }
    }

    private sealed class ProviderRoutingSnapshot
    {
        private readonly IReadOnlyDictionary<ProviderCapabilityKind, ProviderBindingConfig[]> _bindingsByCapability;
        private readonly IReadOnlyDictionary<ProviderCapabilityKind, ProviderSafetyPolicy> _policiesByCapability;

        private ProviderRoutingSnapshot(
            ProviderRoutingSnapshotStamp stamp,
            IReadOnlyDictionary<string, ProviderConnectionConfig> connectionsById,
            IReadOnlySet<string> ambiguousConnectionIds,
            IReadOnlyDictionary<ProviderCapabilityKind, ProviderBindingConfig[]> bindingsByCapability,
            IReadOnlyDictionary<ProviderCapabilityKind, ProviderSafetyPolicy> policiesByCapability)
        {
            Stamp = stamp;
            ConnectionsById = connectionsById;
            AmbiguousConnectionIds = ambiguousConnectionIds;
            _bindingsByCapability = bindingsByCapability;
            _policiesByCapability = policiesByCapability;
        }

        public ProviderRoutingSnapshotStamp Stamp { get; }

        public IReadOnlyDictionary<string, ProviderConnectionConfig> ConnectionsById { get; }

        /// <summary>Connection IDs that appear more than once and are therefore never routable.</summary>
        public IReadOnlySet<string> AmbiguousConnectionIds { get; }

        public ProviderBindingConfig[] GetBindings(ProviderCapabilityKind capability)
            => _bindingsByCapability.TryGetValue(capability, out var bindings)
                ? bindings
                : Array.Empty<ProviderBindingConfig>();

        public ProviderSafetyPolicy GetPolicy(ProviderCapabilityKind capability)
            => _policiesByCapability.TryGetValue(capability, out var policy)
                ? policy
                : ProviderSafetyPolicy.DefaultFor(capability);

        public static ProviderRoutingSnapshot Build(AppConfig cfg, ProviderRoutingSnapshotStamp stamp)
        {
            // Duplicate or case-variant connection IDs cannot identify one owner, so they are
            // excluded instead of letting the case-insensitive dictionary throw for every route.
            var connectionGroups = ProviderRoutingConfigExtensions
                .GetEffectiveConnections(cfg)
                .GroupBy(connection => connection.ConnectionId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var connectionsById = connectionGroups
                .Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase);
            var ambiguousConnectionIds = connectionGroups
                .Where(group => group.Count() > 1)
                .Select(group => group.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var bindingsByCapability = ProviderRoutingConfigExtensions
                .GetEffectiveBindings(cfg)
                .Where(binding => binding.Enabled)
                .GroupBy(binding => binding.Capability)
                .ToDictionary(
                    group => group.Key,
                    group => group
                        .OrderBy(binding => binding.Priority)
                        .ToArray());

            var policiesByCapability = ProviderRoutingConfigExtensions
                .GetEffectivePolicies(cfg)
                .ToDictionary(policy => policy.Capability, ProviderRoutingMapper.ToPolicy);

            return new ProviderRoutingSnapshot(
                stamp,
                connectionsById,
                ambiguousConnectionIds,
                bindingsByCapability,
                policiesByCapability);
        }
    }
}

/// <summary>One eligibility policy for direct routing, failover, and scored selection.</summary>
internal static class ProviderRouteEligibility
{
    public static bool IsSelectable(ProviderRouteDecision decision, bool requireHealthy = false)
        => (!requireHealthy || decision.IsHealthy) && GetBlockReason(decision) is null;

    /// <summary>
    /// True when <paramref name="decision"/> is a same-institution backup whose primary is healthy, or
    /// whose primary is not among the candidates. Such a backup is held in reserve, never selected.
    /// </summary>
    public static bool IsStandbyForHealthyPrimary(ProviderRouteDecision decision, IReadOnlyList<ProviderRouteDecision> candidates)
    {
        if (!decision.IsSameInstitutionStandby)
            return false;

        var primary = candidates.FirstOrDefault(other => other.FailoverForConnectionId is null &&
            string.Equals(other.ConnectionId, decision.FailoverForConnectionId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(other.ExternalAccountId, decision.ExternalAccountId, StringComparison.Ordinal) &&
            other.FallbackConnectionIds.Contains(decision.ConnectionId, StringComparer.OrdinalIgnoreCase));
        return primary is null || primary.IsHealthy;
    }

    public static string? GetBlockReason(ProviderRouteDecision decision, bool allowManualApproval = false)
    {
        if (!string.IsNullOrWhiteSpace(decision.PolicyGate))
            return decision.PolicyGate;

        if (!decision.IsHealthy && decision.SafetyMode == ProviderSafetyMode.NoAutomaticFailover)
            return $"Primary connection '{decision.ConnectionId}' is unhealthy and automatic failover is blocked by policy.";

        // An unhealthy connection is never selected under SameInstitutionOnly. A primary may be
        // replaced by an eligible same-institution backup; that selection is made by the router.
        if (!decision.IsHealthy && decision.SafetyMode == ProviderSafetyMode.SameInstitutionOnly)
        {
            return decision.FailoverForConnectionId is null
                ? $"Primary connection '{decision.ConnectionId}' is unhealthy and no healthy backup reaches the same account at the same institution."
                : $"Same-institution backup '{decision.ConnectionId}' is unhealthy.";
        }

        if (!allowManualApproval && decision.SafetyMode == ProviderSafetyMode.ManualApprovalRequired)
            return $"Capability '{decision.Capability}' requires manual approval before routing.";

        return null;
    }
}

/// <summary>
/// Exposes the provider-family adapters available to routing.
/// </summary>
public interface IProviderFamilyCatalogService
{
    IReadOnlyList<IProviderFamilyAdapter> GetFamilies();

    IProviderFamilyAdapter? GetFamily(string providerFamilyId);
}

internal sealed class ProviderFamilyCatalogService : IProviderFamilyCatalogService
{
    private readonly ProviderRegistry _providerRegistry;
    private readonly IProviderCatalog _providerCatalog;
    private readonly IEnumerable<IOptionsChainProvider> _optionsProviders;
    private readonly IEnumerable<ICorporateActionProvider> _corporateActionProviders;

    public ProviderFamilyCatalogService(
        ProviderRegistry providerRegistry,
        IEnumerable<IOptionsChainProvider> optionsProviders,
        IEnumerable<ICorporateActionProvider> corporateActionProviders,
        IProviderCatalog? providerCatalog = null)
    {
        _providerRegistry = providerRegistry;
        _providerCatalog = providerCatalog ?? new RuntimeProviderCatalog();
        _optionsProviders = optionsProviders;
        _corporateActionProviders = corporateActionProviders;
    }

    public IReadOnlyList<IProviderFamilyAdapter> GetFamilies()
    {
        var families = new Dictionary<string, MutableProviderFamilyAdapter>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in _providerCatalog.GetAll())
        {
            var family = GetOrCreate(families, entry.ProviderId, entry.DisplayName, entry.Description);
            foreach (var descriptor in Describe(entry))
            {
                family.RegisterCapability(descriptor, resolver: null);
            }
        }

        foreach (var sourceId in _providerRegistry.SupportedStreamingSources)
        {
            var entry = _providerCatalog.Get(sourceId);
            var family = GetOrCreate(
                families,
                sourceId,
                entry?.DisplayName ?? sourceId,
                entry?.Description ?? "Legacy streaming provider family");

            family.RegisterCapability(
                new ProviderCapabilityDescriptor(ProviderCapabilityKind.RealtimeMarketData, "Legacy streaming market data", SupportsFailover: true),
                resolver: () => _providerRegistry.CreateStreamingClient(sourceId),
                // Resolution is asynchronous, so read the credentials ahead of the construction
                // instead of letting it wait on credential storage.
                asyncResolver: async ct => await _providerRegistry.CreateStreamingClientAsync(sourceId, ct).ConfigureAwait(false),
                // A registered factory proves nothing about the vendor or this connection's credentials.
                tester: static (_, _) => Task.FromResult(ProviderConnectionTestResult.Unverified(
                    ["Streaming factory is registered; no vendor contact was made."],
                    DateTimeOffset.UtcNow)));
        }

        foreach (var historical in _providerRegistry.GetProviders<IHistoricalDataProvider>())
        {
            var family = GetOrCreate(families, historical.ProviderId, historical.ProviderDisplayName, historical.ProviderDescription);
            family.RegisterCapability(new ProviderCapabilityDescriptor(ProviderCapabilityKind.HistoricalBars, "Legacy historical bars provider"), () => historical, (_, ct) => TestAvailabilityAsync(historical.IsAvailableAsync, ct));
            if (historical.SupportsTrades)
                family.RegisterCapability(new ProviderCapabilityDescriptor(ProviderCapabilityKind.HistoricalTrades, "Legacy historical trades provider"), () => historical);
            if (historical.SupportsQuotes)
                family.RegisterCapability(new ProviderCapabilityDescriptor(ProviderCapabilityKind.HistoricalQuotes, "Legacy historical quotes provider"), () => historical);
            if (historical.SupportsDividends || historical.SupportsSplits)
                family.RegisterCapability(new ProviderCapabilityDescriptor(ProviderCapabilityKind.CorporateActions, "Corporate action history provider"), () => historical);

            family.RegisterCapability(new ProviderCapabilityDescriptor(ProviderCapabilityKind.ReferenceData, "Reference data inferred from historical provider"), () => historical);
            family.RegisterCapability(new ProviderCapabilityDescriptor(ProviderCapabilityKind.SecurityMasterSeed, "Security master seeding inferred from historical provider"), () => historical);
        }

        foreach (var search in _providerRegistry.GetProviders<ISymbolSearchProvider>())
        {
            var family = GetOrCreate(families, search.ProviderId, search.ProviderDisplayName, search.ProviderDescription);
            family.RegisterCapability(new ProviderCapabilityDescriptor(ProviderCapabilityKind.SymbolSearch, "Legacy symbol search provider"), () => search, (_, ct) => TestAvailabilityAsync(search.IsAvailableAsync, ct));
            family.RegisterCapability(new ProviderCapabilityDescriptor(ProviderCapabilityKind.ReferenceData, "Reference data inferred from symbol search"), () => search);
            family.RegisterCapability(new ProviderCapabilityDescriptor(ProviderCapabilityKind.SecurityMasterSeed, "Security master seed provider inferred from symbol search"), () => search);
        }

        foreach (var options in _optionsProviders)
        {
            var family = GetOrCreate(families, options.ProviderId, options.ProviderDisplayName, options.ProviderDescription);
            family.RegisterCapability(new ProviderCapabilityDescriptor(ProviderCapabilityKind.OptionsChain, "Options chain provider"), () => options);
        }

        foreach (var corporateActions in _corporateActionProviders)
        {
            var family = GetOrCreate(families, corporateActions.ProviderId, corporateActions.ProviderId, "Corporate action provider");
            family.RegisterCapability(new ProviderCapabilityDescriptor(ProviderCapabilityKind.CorporateActions, "Corporate action provider"), () => corporateActions);
            family.RegisterCapability(new ProviderCapabilityDescriptor(ProviderCapabilityKind.FactorSchedule, "Factor schedule provider"), () => corporateActions);
        }

        RegisterOptionalCapability<IProviderNewsService>(families, ProviderCapabilityKind.News, "Provider news service");
        RegisterOptionalCapability<IProviderScannerService>(families, ProviderCapabilityKind.Scanner, "Provider scanner service");
        RegisterOptionalCapability<IProviderPnlStream>(families, ProviderCapabilityKind.PnLStream, "Provider P&L stream", requiresAccountBinding: true, supportsFailover: false);
        RegisterOptionalCapability<ITradingCalendarProvider>(families, ProviderCapabilityKind.TradingCalendar, "Trading calendar provider");
        RegisterOptionalCapability<IMarketRuleProvider>(families, ProviderCapabilityKind.MarketRules, "Market rule provider");
        RegisterOptionalCapability<IProviderInstrumentDiscoveryService>(families, ProviderCapabilityKind.InstrumentDiscovery, "Instrument discovery provider");

        return families.Values.Cast<IProviderFamilyAdapter>().ToArray();
    }

    public IProviderFamilyAdapter? GetFamily(string providerFamilyId)
        => GetFamilies().FirstOrDefault(f => string.Equals(f.ProviderFamilyId, providerFamilyId, StringComparison.OrdinalIgnoreCase));

    private static MutableProviderFamilyAdapter GetOrCreate(
        IDictionary<string, MutableProviderFamilyAdapter> families,
        string providerFamilyId,
        string displayName,
        string description)
    {
        if (!families.TryGetValue(providerFamilyId, out var adapter))
        {
            adapter = new MutableProviderFamilyAdapter(providerFamilyId, displayName, description);
            families[providerFamilyId] = adapter;
        }

        return adapter;
    }

    private void RegisterOptionalCapability<TProvider>(
        IDictionary<string, MutableProviderFamilyAdapter> families,
        ProviderCapabilityKind capability,
        string description,
        bool requiresAccountBinding = false,
        bool supportsFailover = true)
        where TProvider : class, IProviderMetadata
    {
        foreach (var provider in _providerRegistry.GetProviders<TProvider>())
        {
            var family = GetOrCreate(
                families,
                provider.ProviderId,
                provider.ProviderDisplayName,
                provider.ProviderDescription);

            family.RegisterCapability(
                new ProviderCapabilityDescriptor(capability, description, requiresAccountBinding, supportsFailover),
                () => provider);
        }
    }

    private static IEnumerable<ProviderCapabilityDescriptor> Describe(ProviderCatalogEntry entry)
    {
        if (entry.Capabilities.SupportsStreaming)
            yield return new ProviderCapabilityDescriptor(ProviderCapabilityKind.RealtimeMarketData, "Catalog-derived realtime market data");

        if (entry.Capabilities.SupportsAdjustedPrices || entry.Capabilities.SupportsIntraday)
            yield return new ProviderCapabilityDescriptor(ProviderCapabilityKind.HistoricalBars, "Catalog-derived historical bars");

        if (entry.Capabilities.SupportsTrades)
            yield return new ProviderCapabilityDescriptor(ProviderCapabilityKind.HistoricalTrades, "Catalog-derived historical trades");

        if (entry.Capabilities.SupportsQuotes)
            yield return new ProviderCapabilityDescriptor(ProviderCapabilityKind.HistoricalQuotes, "Catalog-derived historical quotes");

        if (entry.Capabilities.SupportsDividends || entry.Capabilities.SupportsSplits)
            yield return new ProviderCapabilityDescriptor(ProviderCapabilityKind.CorporateActions, "Catalog-derived corporate actions");

    }

    private static async Task<ProviderConnectionTestResult> TestAvailabilityAsync(
        Func<CancellationToken, Task<bool>> availability,
        CancellationToken ct)
    {
        // The family-level provider instance holds process-wide credentials (or none), and many
        // IsAvailableAsync implementations return true without contacting anyone, so a pass here
        // cannot verify a particular connection. A failure is still a real failure.
        var available = await availability(ct).ConfigureAwait(false);
        return available
            ? ProviderConnectionTestResult.Unverified(
                ["Family-level availability probe passed; this connection's own credentials were not exercised."],
                DateTimeOffset.UtcNow)
            : ProviderConnectionTestResult.Failed(["Family-level availability probe failed."], DateTimeOffset.UtcNow);
    }
}

internal sealed class MutableProviderFamilyAdapter : IProviderFamilyAdapter
{
    private readonly Dictionary<ProviderCapabilityKind, ProviderCapabilityDescriptor> _descriptors = new();
    private readonly Dictionary<ProviderCapabilityKind, Func<object?>?> _resolvers = new();
    private readonly Dictionary<ProviderCapabilityKind, Func<CancellationToken, ValueTask<object?>>> _asyncResolvers = new();
    private Func<string, CancellationToken, Task<ProviderConnectionTestResult>>? _tester;

    public MutableProviderFamilyAdapter(string providerFamilyId, string displayName, string description)
    {
        ProviderFamilyId = providerFamilyId;
        DisplayName = displayName;
        Description = description;
    }

    public string ProviderFamilyId { get; }

    public string DisplayName { get; }

    public string Description { get; }

    public IReadOnlyList<ProviderCapabilityDescriptor> CapabilityDescriptors => _descriptors.Values.ToArray();

    public bool SupportsCapability(ProviderCapabilityKind capability) => _descriptors.ContainsKey(capability);

    public Task InitializeConnectionAsync(string connectionId, ProviderConnectionScope scope, CancellationToken ct = default)
        => Task.CompletedTask;

    public async Task<ProviderConnectionTestResult> TestConnectionAsync(string connectionId, CancellationToken ct = default)
    {
        if (_tester is null)
        {
            return ProviderConnectionTestResult.Unverified(
                ["No provider-specific test is registered for this family yet."],
                DateTimeOffset.UtcNow);
        }

        return await _tester(connectionId, ct).ConfigureAwait(false);
    }

    public ValueTask<object?> ResolveCapabilityAsync(ProviderCapabilityKind capability, CancellationToken ct = default)
        => _asyncResolvers.TryGetValue(capability, out var asyncResolver)
            ? asyncResolver(ct)
            : ValueTask.FromResult(_resolvers.TryGetValue(capability, out var resolver) ? resolver?.Invoke() : null);

    /// <param name="asyncResolver">
    /// Preferred over <paramref name="resolver"/> when both are given. Belongs to the same
    /// registration: it is kept only when this call is the one that supplies the resolver.
    /// </param>
    public void RegisterCapability(
        ProviderCapabilityDescriptor descriptor,
        Func<object?>? resolver,
        Func<string, CancellationToken, Task<ProviderConnectionTestResult>>? tester = null,
        Func<CancellationToken, ValueTask<object?>>? asyncResolver = null)
    {
        if (!_descriptors.ContainsKey(descriptor.Kind))
            _descriptors[descriptor.Kind] = descriptor;

        // Catalog metadata registers a null placeholder before the runtime implementations.
        // Upgrade that placeholder, but keep the first concrete sync/async registration intact.
        if (!_resolvers.TryGetValue(descriptor.Kind, out var existingResolver) ||
            (existingResolver is null && !_asyncResolvers.ContainsKey(descriptor.Kind)))
        {
            _resolvers[descriptor.Kind] = resolver;
            if (asyncResolver is not null)
                _asyncResolvers[descriptor.Kind] = asyncResolver;
        }

        _tester ??= tester;
    }
}

internal sealed class DefaultProviderConnectionHealthSource : IProviderConnectionHealthSource
{
    private readonly UI.ConfigStore _store;
    private readonly ProviderConnectionOutcomeStore? _outcomes;
    private readonly IScopedProviderCredentialStore? _vault;
    private readonly ILogger<DefaultProviderConnectionHealthSource>? _logger;

    public DefaultProviderConnectionHealthSource(
        UI.ConfigStore store,
        ProviderConnectionOutcomeStore? outcomes = null,
        IScopedProviderCredentialStore? vault = null,
        ILogger<DefaultProviderConnectionHealthSource>? logger = null)
    {
        _store = store;
        _outcomes = outcomes;
        _vault = vault;
        _logger = logger;
    }

    public ValueTask<ProviderConnectionHealthSnapshot> GetHealthAsync(
        string connectionId,
        string providerFamilyId,
        CancellationToken ct = default)
        => GetCoreAsync(connectionId, providerFamilyId);

    /// <summary>
    /// Health from the last test, discovery and sync made with this connection's own login. Runtime
    /// metrics are not used: they do not carry connection ownership provenance, and even an exact ID
    /// match cannot establish it. A connection with no such outcome stays neutral unknown.
    /// </summary>
    public ValueTask<ProviderConnectionHealthSnapshot> GetConnectionHealthAsync(
        string connectionId,
        string providerFamilyId,
        CancellationToken ct = default)
        => GetOwnedHealthAsync(connectionId, providerFamilyId, null, ct);

    /// <summary>As for the connection, but only this account's own syncs count. Tests and discovery are the shared login's.</summary>
    public ValueTask<ProviderConnectionHealthSnapshot> GetAccountHealthAsync(
        string connectionId,
        string providerFamilyId,
        string externalAccountId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalAccountId);
        return GetOwnedHealthAsync(connectionId, providerFamilyId, externalAccountId.Trim(), ct);
    }

    private async ValueTask<ProviderConnectionHealthSnapshot> GetOwnedHealthAsync(
        string connectionId,
        string providerFamilyId,
        string? onlyAccount,
        CancellationToken ct)
    {
        var matches = (ProviderRoutingConfigExtensions.GetSection(_store.Load()).Connections ?? [])
            .Where(connection => string.Equals(connection.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches is not [{ } owned]
            || string.IsNullOrWhiteSpace(owned.TenantId)
            || string.IsNullOrWhiteSpace(owned.ExternalAccountId)
            || string.IsNullOrWhiteSpace(owned.CredentialEnvironment))
            return await UnknownHealth(connectionId, providerFamilyId).ConfigureAwait(false);

        var scope = new ProviderCredentialScope(owned.TenantId, owned.ConnectionId, owned.ExternalAccountId, owned.CredentialEnvironment);
        var enabledAccounts = ProviderConnectionAccounts.Of(owned).Where(static account => account.Enabled)
            .Select(static account => account.ExternalAccountId).ToArray();
        var accounts = enabledAccounts
            .Where(account => onlyAccount is null || string.Equals(account.Trim(), onlyAccount, StringComparison.Ordinal)).ToArray();
        // Each account keeps its own sync outcome. Tests and discovery are about the login, which is held
        // under the connection's own account even when that account's sync is off.
        var outcomes = new List<ProviderConnectionOutcome>();
        var syncs = new List<ProviderConnectionOutcome>();
        DateTimeOffset? lastLoginSync = null;
        if (_outcomes is not null)
        {
            var retained = await _outcomes.GetByAccountAsync(scope, ct).ConfigureAwait(false);
            outcomes.AddRange(retained.Where(entry => entry.ExternalAccountId == scope.ExternalAccountId
                && entry.Outcome.Check is not ProviderConnectionCheck.Sync).Select(static entry => entry.Outcome));
            syncs.AddRange(retained.Where(entry => entry.Outcome.Check is ProviderConnectionCheck.Sync
                && accounts.Contains(entry.ExternalAccountId, StringComparer.Ordinal)).Select(static entry => entry.Outcome));
            outcomes.AddRange(syncs);
            // Any account's sync signs in with the shared login, so it also shows that the login works again.
            lastLoginSync = retained.Where(entry => entry.Outcome is { Check: ProviderConnectionCheck.Sync, Succeeded: true }
                && enabledAccounts.Contains(entry.ExternalAccountId, StringComparer.Ordinal))
                .Select(static entry => (DateTimeOffset?)entry.Outcome.ObservedAt).Max();
        }
        var (credentials, credentialsUnread) = await ReadCredentialStatusAsync(owned.ProviderFamilyId, scope, ct).ConfigureAwait(false);
        if (LastTest(credentials) is { } test)
            outcomes.Add(test);
        if (outcomes.Count == 0)
            return await UnknownHealth(connectionId, providerFamilyId).ConfigureAwait(false);

        // A failure stands until the same check, or one that exercises more of the connection, succeeds
        // later. A login test that passes does not show that a failed account sync now works. Each account
        // retains only its last sync, so another account's success never ends an account's sync failure.
        var failure = outcomes
            .Where(outcome => !outcome.Succeeded && (outcome.Check is ProviderConnectionCheck.Sync || !(lastLoginSync > outcome.ObservedAt) && !outcomes.Any(later =>
                later.Succeeded && later.Check >= outcome.Check && later.ObservedAt > outcome.ObservedAt)))
            .MaxBy(static outcome => outcome.ObservedAt);
        // A success proves only the credentials it signed in with. It still ends the failures before it, so
        // replacing credentials leaves the connection unknown rather than bringing an old failure back.
        // A failure that another account's sync ended is not a success of this account either.
        var decisive = failure ?? outcomes
            .Where(outcome => outcome.Succeeded && !credentialsUnread && UsedCurrentCredentials(outcome, credentials))
            .MaxBy(static outcome => outcome.ObservedAt);
        if (decisive is null)
            return await UnknownHealth(connectionId, providerFamilyId).ConfigureAwait(false);
        var check = decisive.Check.ToString().ToLowerInvariant();
        // Account numbers stay out of the status; the count shows that not every account is affected.
        var share = decisive.Check is ProviderConnectionCheck.Sync && accounts.Length > 1
            ? $" for {syncs.Count(sync => sync.Succeeded == decisive.Succeeded && (failure is not null || UsedCurrentCredentials(sync, credentials)))} of {accounts.Length} accounts" : string.Empty;
        return new ProviderConnectionHealthSnapshot(
            ConnectionId: connectionId,
            ProviderFamilyId: providerFamilyId,
            IsHealthy: failure is null,
            Status: failure is null
                ? $"healthy: last {check} succeeded{share}"
                : failure.FailureKind is { } kind ? $"impaired: last {check} failed{share} ({kind})" : $"impaired: last {check} failed{share}",
            Score: failure is null ? 100 : 0,
            CheckedAt: decisive.ObservedAt);
    }

    // Without a vault, or for a family the vault does not hold, there are no credentials to compare.
    private async Task<(ProviderCredentialStoreStatus? Status, bool Unread)> ReadCredentialStatusAsync(
        string providerFamilyId, ProviderCredentialScope scope, CancellationToken ct)
    {
        if (_vault is null || ProviderCredentialCatalog.Find(providerFamilyId) is not { RequiresCredentials: true } provider)
            return (null, false);
        try
        {
            return (await _vault.GetScopedStatusAsync(provider.ProviderId, scope, ct).ConfigureAwait(false), false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An unreadable vault proves nothing about the connection. Its message can name secret paths.
            _logger?.LogWarning("Saved credential status could not be read for {ConnectionId}; failure type {FailureType}",
                scope.ConnectionId, ex.GetType().Name);
            return (null, true);
        }
    }

    // The vault keeps the last verification of each connection's saved credentials, and clears it when
    // they change, so a test of replaced credentials is never reported.
    private static ProviderConnectionOutcome? LastTest(ProviderCredentialStoreStatus? status)
    {
        if (status is null)
            return null;
        var generation = status.AuditMetadata.GetValueOrDefault("credentialGeneration");
        return status.VerificationState switch
        {
            ProviderVerificationStateDto.Verified when (status.LastSuccessfulAt ?? status.LastVerifiedAt) is { } at
                => new ProviderConnectionOutcome(ProviderConnectionCheck.Test, true, at) { CredentialGeneration = generation },
            ProviderVerificationStateDto.Failed when (status.LastFailureAt ?? status.LastVerifiedAt) is { } at
                => new ProviderConnectionOutcome(ProviderConnectionCheck.Test, false, at) { CredentialGeneration = generation },
            _ => null
        };
    }

    // An outcome that does not name its credentials, from the host's shared adapter or an earlier
    // version, counts when it is no older than the saved ones.
    private static bool UsedCurrentCredentials(ProviderConnectionOutcome outcome, ProviderCredentialStoreStatus? credentials)
        => credentials is null
            || credentials.UpdatedAt is { } savedAt
                && (string.IsNullOrEmpty(outcome.CredentialGeneration)
                    ? outcome.ObservedAt >= savedAt
                    : outcome.CredentialGeneration == credentials.AuditMetadata.GetValueOrDefault("credentialGeneration"));

    private ValueTask<ProviderConnectionHealthSnapshot> GetCoreAsync(string connectionId, string providerFamilyId)
    {
        var metrics = _store.TryLoadProviderMetrics();
        var match = metrics?.Providers.FirstOrDefault(p =>
            string.Equals(p.ProviderId, connectionId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.ProviderId, providerFamilyId, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            return UnknownHealth(connectionId, providerFamilyId);
        }

        return ValueTask.FromResult(new ProviderConnectionHealthSnapshot(
            ConnectionId: connectionId,
            ProviderFamilyId: providerFamilyId,
            IsHealthy: match.IsConnected,
            Status: match.IsConnected ? "healthy" : "degraded",
            Score: Math.Clamp(match.DataQualityScore, 0, 100),
            CheckedAt: match.Timestamp));
    }

    private static ValueTask<ProviderConnectionHealthSnapshot> UnknownHealth(string connectionId, string providerFamilyId)
        => ValueTask.FromResult(new ProviderConnectionHealthSnapshot(
            ConnectionId: connectionId,
            ProviderFamilyId: providerFamilyId,
            // Unknown is not the same as healthy: leave IsHealthy true so routing does not go dark,
            // but report no score so trust and selection treat it as unknown rather than perfect.
            IsHealthy: true,
            Status: "unknown",
            Score: null,
            CheckedAt: DateTimeOffset.UtcNow));
}

internal sealed class DefaultProviderCertificationRunner : IProviderCertificationRunner
{
    public async Task<ProviderCertificationRunResult> RunAsync(
        string connectionId,
        IProviderFamilyAdapter adapter,
        CancellationToken ct = default)
    {
        var test = await adapter.TestConnectionAsync(connectionId, ct).ConfigureAwait(false);
        return ProviderCertificationOutcomes.ToRunResult(connectionId, test);
    }
}

/// <summary>Maps connection test results onto certification run results.</summary>
internal static class ProviderCertificationOutcomes
{
    public static ProviderCertificationRunResult ToRunResult(string connectionId, ProviderConnectionTestResult test)
    {
        var outcome = test.VerificationOutcome;
        return new ProviderCertificationRunResult(
            ConnectionId: connectionId,
            Success: outcome == ProviderVerificationOutcome.Verified,
            Status: outcome.ToString(),
            Checks: test.Checks,
            RanAt: test.TestedAt,
            Outcome: outcome);
    }
}
