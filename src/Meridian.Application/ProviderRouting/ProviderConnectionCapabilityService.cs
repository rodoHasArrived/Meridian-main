using Meridian.Contracts.Api;
using Meridian.Contracts.Integrations;
using Meridian.Core.Config;
using Meridian.ProviderSdk;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// Reports, for each connection a tenant owns, what the connection is configured to do capability by
/// capability and why, and whether the running host uses it. It reads retained configuration, the
/// adapter catalog and the adapters already running: it contacts no
/// institution, and it never states what an institution has granted to an account.
/// </summary>
public sealed class ProviderConnectionCapabilityService
{
    internal const string ScopeNote =
        "This is Meridian's configuration. It is not evidence of what the institution permits on the account, and it does not show whether the connection is reachable now.";

    internal const string AssumedNote =
        "Capabilities marked as assumed come from the connection's type; no adapter registered them, so nothing has checked that this provider offers them.";

    internal const string DeclaredNote =
        "Capabilities marked as declared name the adapter code in this build that implements them. A declaration is not a successful connection and not the institution's permission.";

    /// <summary>The adapter reads the fact with the account; no binding selects it.</summary>
    internal const string ReportedOnlyState = "ReportedOnly";

    /// <summary>The provider's declarations are complete and do not include the fact.</summary>
    internal const string NotOfferedState = "NotOffered";

    private readonly UI.ConfigStore _store;
    private readonly IProviderFamilyCatalogService _catalog;
    private readonly TimeProvider _time;
    private readonly ProviderConnectionRuntimeService? _runtime;
    private readonly IProviderIntegrationManifestStore? _manifests;
    private readonly ILogger _logger;

    public ProviderConnectionCapabilityService(
        UI.ConfigStore store,
        IProviderFamilyCatalogService catalog,
        TimeProvider? timeProvider = null,
        ProviderConnectionRuntimeService? runtime = null,
        IProviderIntegrationManifestStore? manifests = null,
        ILogger<ProviderConnectionCapabilityService>? logger = null)
    {
        _store = store;
        _catalog = catalog;
        _time = timeProvider ?? TimeProvider.System;
        _runtime = runtime;
        _manifests = manifests;
        _logger = logger ?? NullLogger<ProviderConnectionCapabilityService>.Instance;
    }

    /// <summary>Reports every connection retained for the authorized tenant, routed or set up through an integration manifest.</summary>
    public async Task<IReadOnlyList<ProviderConnectionCapabilityReportDto>> GetReportsForTenantAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ct.ThrowIfCancellationRequested();
        var tenant = tenantId.Trim();

        var cfg = _store.Load();
        var section = ProviderRoutingConfigExtensions.GetSection(cfg);
        // A connection id configured more than once has no single owner and is never routable, so it
        // is not reported, as in the connection list.
        var connections = ManifestConnectionLinkService.OwnedBy(cfg, tenant);
        var byId = connections.ToDictionary(connection => connection.ConnectionId, StringComparer.OrdinalIgnoreCase);
        var manifests = await ManifestConnectionReports.ReadAsync(_manifests, tenant, connections.Length > 0, ct).ConfigureAwait(false);
        if (connections.Length == 0 && manifests is not { Count: > 0 })
            return [];

        var bindings = ProviderRoutingConfigExtensions.GetEffectiveBindings(cfg)
            .Where(binding => binding.Enabled)
            .ToArray();
        var configuredPolicies = (section.Policies ?? [])
            .Select(policy => policy.Capability)
            .ToHashSet();
        var policies = EffectivePolicies(cfg);
        var certifications = (section.Certifications ?? [])
            .GroupBy(certification => certification.ConnectionId, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase);
        var adapters = new Dictionary<string, IProviderFamilyAdapter?>(StringComparer.OrdinalIgnoreCase);
        var now = _time.GetUtcNow();

        var reports = connections
            .Select(connection =>
            {
                ct.ThrowIfCancellationRequested();
                if (!adapters.TryGetValue(connection.ProviderFamilyId, out var adapter))
                {
                    adapter = _catalog.GetFamily(connection.ProviderFamilyId);
                    adapters[connection.ProviderFamilyId] = adapter;
                }

                certifications.TryGetValue(connection.ConnectionId, out var certification);
                return ProviderConnectionRouting.Describe(cfg, connection,
                    BuildReport(connection, adapter, bindings, policies, configuredPolicies, certification, now)
                        with
                    { Runtime = _runtime?.Describe(cfg, connection) }, _catalog.GetFamily);
            })
            .Select(report => manifests is null ? report with { Notes = [.. report.Notes, ManifestConnectionReports.UnreadableNote] } : report)
            .Concat((manifests ?? []).Select(connection => ManifestConnectionReports.Build(connection, byId, policies, configuredPolicies)))
            .OrderBy(report => report.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(report => report.ConnectionId, StringComparer.Ordinal)
            .ToArray();
        return reports;
    }

    /// <summary>
    /// Adds one binding for each named capability of a connection the tenant owns, and returns the
    /// updated report. Null when the tenant owns no such connection. A capability already bound to the
    /// connection is left as it is. Nothing is added when any named capability may not be bound here.
    /// </summary>
    public async Task<ProviderConnectionCapabilityReportDto?> BindForTenantAsync(
        string connectionId,
        string tenantId,
        IReadOnlyList<string> capabilities,
        string actor,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentNullException.ThrowIfNull(capabilities);
        // Names only: a number would parse as a kind the operator was never shown.
        var names = Enum.GetNames<ProviderCapabilityKind>();
        if (capabilities.Count == 0 || capabilities.Any(name => !names.Contains(name, StringComparer.Ordinal)))
            throw new ArgumentException("Choose at least one capability from the connection's own list.", nameof(capabilities));

        var id = connectionId.Trim();
        ProviderBindingConfig[] added = [];
        var found = await _store.UpdateRequiredAsync(cfg =>
        {
            var connection = ManifestConnectionLinkService.OwnedBy(cfg, tenantId.Trim())
                .SingleOrDefault(candidate => string.Equals(candidate.ConnectionId, id, StringComparison.OrdinalIgnoreCase));
            if (connection is null)
                return (cfg, false);

            var rows = DescribeForBinding(cfg, connection).Capabilities.ToDictionary(row => row.Capability, StringComparer.Ordinal);
            var section = ProviderRoutingConfigExtensions.GetSection(cfg);
            var bindings = (section.Bindings ?? []).ToList();
            var retained = bindings.Count;
            foreach (var name in capabilities.Distinct(StringComparer.Ordinal))
            {
                if (!rows.TryGetValue(name, out var row))
                    throw new InvalidOperationException($"{name} is not offered by this connection. Reload it and choose again.");
                if (row.EnabledBindingCount > 0)
                    continue;
                if (!row.CanBind)
                    throw new InvalidOperationException($"{name} was not routed. {row.BindNote ?? row.Reason}");
                bindings.Add(ProviderConnectionRouting.NewBinding(connection, Enum.Parse<ProviderCapabilityKind>(name), bindings, actor));
            }

            added = [.. bindings.Skip(retained)];

            return bindings.Count == retained
                ? (cfg, true)
                : (cfg with { ProviderConnections = section with { Bindings = [.. bindings] } }, true);
        }, ct).ConfigureAwait(false);
        foreach (var binding in added)
        {
            _logger.LogInformation("Binding {BindingId} for {Capability} added to provider connection {ConnectionId} for tenant {TenantId} by {Actor}.",
                binding.BindingId, binding.Capability, binding.ConnectionId, tenantId, actor);
        }

        return found ? await ReportAsync(id, tenantId, ct).ConfigureAwait(false) : null;
    }

    /// <summary>
    /// Removes one retained binding of a connection the tenant owns, and returns the updated report.
    /// Null when the tenant owns no such connection. Order bindings are refused.
    /// </summary>
    public async Task<ProviderConnectionCapabilityReportDto?> UnbindForTenantAsync(
        string connectionId, string tenantId, string bindingId, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var id = connectionId.Trim();
        var removed = await _store.UpdateRequiredAsync(cfg =>
        {
            var connection = ManifestConnectionLinkService.OwnedBy(cfg, tenantId.Trim())
                .SingleOrDefault(candidate => string.Equals(candidate.ConnectionId, id, StringComparison.OrdinalIgnoreCase));
            if (connection is null)
                return (cfg, (ProviderBindingConfig?)null);

            var matches = ProviderConnectionBindings.Of(cfg, connection)
                .Where(binding => string.Equals(binding.BindingId, bindingId, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 0)
                throw new InvalidOperationException("That binding is no longer retained for this connection. Reload its routing.");
            if (matches.Length > 1)
                throw new InvalidOperationException("More than one binding has that identity, so none was removed. Correct the provider configuration.");
            if (ProviderConnectionBindings.RemovalRefusal(matches[0]) is { } refusal)
                throw new InvalidOperationException(refusal);

            var section = ProviderRoutingConfigExtensions.GetSection(cfg);
            return (cfg with
            {
                ProviderConnections = section with { Bindings = [.. section.Bindings!.Where(binding => !ReferenceEquals(binding, matches[0]))] }
            }, matches[0]);
        }, ct).ConfigureAwait(false);
        if (removed is null)
            return null;

        _logger.LogInformation("Binding {BindingId} for {Capability} removed from provider connection {ConnectionId} for tenant {TenantId} by {Actor}.",
            removed.BindingId, removed.Capability, removed.ConnectionId, tenantId, actor);
        return await ReportAsync(id, tenantId, ct).ConfigureAwait(false);
    }

    private async Task<ProviderConnectionCapabilityReportDto?> ReportAsync(string connectionId, string tenantId, CancellationToken ct)
        => (await GetReportsForTenantAsync(tenantId, ct).ConfigureAwait(false))
            .SingleOrDefault(report => report.Source is null && string.Equals(report.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));

    private ProviderConnectionCapabilityReportDto DescribeForBinding(AppConfig cfg, ProviderConnectionConfig connection)
        => ProviderConnectionRouting.Describe(cfg, connection, BuildReport(
            connection,
            _catalog.GetFamily(connection.ProviderFamilyId),
            ProviderRoutingConfigExtensions.GetEffectiveBindings(cfg).Where(binding => binding.Enabled).ToArray(),
            EffectivePolicies(cfg),
            configuredPolicies: new HashSet<ProviderCapabilityKind>(),
            certification: null,
            _time.GetUtcNow()), _catalog.GetFamily);

    private static Dictionary<ProviderCapabilityKind, ProviderSafetyPolicy> EffectivePolicies(AppConfig cfg)
        => ProviderRoutingConfigExtensions.GetEffectivePolicies(cfg)
            .GroupBy(policy => policy.Capability)
            .ToDictionary(group => group.Key, group => ProviderRoutingMapper.ToPolicy(group.First()));

    internal static ProviderConnectionCapabilityReportDto BuildReport(
        ProviderConnectionConfig connection,
        IProviderFamilyAdapter? adapter,
        IReadOnlyList<ProviderBindingConfig> enabledBindings,
        IReadOnlyDictionary<ProviderCapabilityKind, ProviderSafetyPolicy> policies,
        IReadOnlySet<ProviderCapabilityKind> configuredPolicies,
        ProviderCertificationConfig? certification,
        DateTimeOffset now)
    {
        var rows = new List<ProviderConnectionCapabilityRowDto>();
        foreach (var capability in Enum.GetValues<ProviderCapabilityKind>())
        {
            var bound = enabledBindings
                .Where(binding => binding.Capability == capability &&
                    string.Equals(binding.ConnectionId, connection.ConnectionId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            // The router skips a binding that names an account this connection cannot serve.
            var usable = bound.Where(binding => ProviderBindingAccounts.RefusalFor(binding, connection) is null).ToArray();
            var accountRefusal = bound.Length > 0 && usable.Length == 0 ? ProviderBindingAccounts.RefusalFor(bound[0], connection) : null;
            // The router checks Enabled before it asks what a connection offers. Asking as if enabled
            // keeps a disabled connection's rows, each then reported as disabled.
            var support = ProviderConnectionCapabilitySupport.Evaluate(connection with { Enabled = true }, adapter, capability);
            // A capability the connection neither offers nor is bound to is not a row: listing every
            // kind for every connection would bury the ones that matter. The exception is a financing,
            // settlement or borrow fact on an account connection whose adapters are declared: a blank
            // there could be read as "none owed", so the report says it is not offered.
            var statesAbsence = ProviderSafetyModes.IsReportedOnly(capability)
                && connection.ConnectionType is (ProviderConnectionType.Brokerage or ProviderConnectionType.Bank or ProviderConnectionType.Custodian)
                && ProviderAccountCapabilityCatalog.Describes(connection.ProviderFamilyId);
            if (!statesAbsence && bound.Length == 0 && support.Basis is ProviderCapabilitySupportBasis.NotSupported
                    or ProviderCapabilitySupportBasis.NotRequestedByTemplate)
            {
                continue;
            }

            var policy = policies.TryGetValue(capability, out var configured)
                ? configured
                : ProviderSafetyPolicy.DefaultFor(capability);
            var accountScoped = usable.Count(binding => binding.Target?.AccountId is not null);
            var (state, reason) = Describe(connection, capability, support, usable.Length, accountScoped, policy, accountRefusal);
            if (usable.Length > 0 && usable.Length < bound.Length)
                reason += $" {bound.Length - usable.Length} more name an account the connection cannot use for this, and are skipped.";
            rows.Add(new ProviderConnectionCapabilityRowDto(
                Capability: capability.ToString(),
                Support: support.Basis.ToString(),
                State: state,
                Reason: reason,
                IsAccountCapability: ProviderSafetyModes.IsAccountCapability(capability),
                SendsInstructions: ProviderConnectionCapabilitySupport.IsInstructionCapability(capability),
                EnabledBindingCount: bound.Length,
                AccountScopedBindingCount: accountScoped,
                SafetyMode: policy.Mode.ToString(),
                RequiresExplicitBinding: policy.RequireExplicitBinding,
                RequiresProductionReady: policy.RequireProductionReady,
                PolicyIsDefault: !configuredPolicies.Contains(capability),
                // A stub or registry adapter can declare a capability too; only a catalog
                // declaration has a type and contract to name.
                DeclaredBy: support.Basis is ProviderCapabilitySupportBasis.DeclaredByAdapter
                        or ProviderCapabilitySupportBasis.RefusedByConnectionMode
                    ? ProviderConnectionCapabilitySupport.DescribeDeclaration(connection, capability)
                    : null));
        }

        var notes = new List<string> { ScopeNote };
        if (rows.Any(row => row.Support == nameof(ProviderCapabilitySupportBasis.AssumedFromConnectionType)))
            notes.Add(AssumedNote);
        if (rows.Any(row => row.DeclaredBy is not null))
            notes.Add(DeclaredNote);

        return new ProviderConnectionCapabilityReportDto(
            ConnectionId: connection.ConnectionId,
            DisplayName: connection.DisplayName,
            ProviderFamilyId: connection.ProviderFamilyId,
            ConnectionType: connection.ConnectionType.ToString(),
            ConnectionMode: connection.ConnectionMode.ToString(),
            Enabled: connection.Enabled,
            ProductionReady: connection.ProductionReady,
            ExternalAccountId: connection.ExternalAccountId,
            Certification: certification is null
                ? null
                : new ProviderConnectionCertificationSummaryDto(
                    certification.Status,
                    certification.LastRunAt,
                    certification.ExpiresAt,
                    Expired: certification.ExpiresAt is { } expires && expires <= now),
            Capabilities: rows,
            Notes: notes)
        { Accounts = connection.Accounts };
    }

    private static (string State, string Reason) Describe(
        ProviderConnectionConfig connection,
        ProviderCapabilityKind capability,
        ProviderCapabilitySupportEvaluation support,
        int boundCount,
        int accountScopedCount,
        ProviderSafetyPolicy policy,
        string? accountRefusal)
    {
        // What the provider's adapters never read stays not offered when the connection is enabled.
        var reportedOnly = boundCount == 0 && accountRefusal is null && ProviderSafetyModes.IsReportedOnly(capability);
        if (reportedOnly && !support.IsSupported)
            return (NotOfferedState, support.Reason!);

        if (!connection.Enabled)
            return ("ConnectionDisabled", "The connection is disabled, so nothing is routed to it.");

        if (support.Basis is ProviderCapabilitySupportBasis.RefusedByConnectionMode)
            return ("BlockedByConnectionMode", support.Reason!);

        if (reportedOnly)
            return (ReportedOnlyState, "Read together with the account's balances. Nothing is routed by it, so it needs no binding.");

        if (!support.IsSupported)
        {
            // Only reachable with a binding: the binding names a capability the connection does not offer.
            return ("BoundButNotSupported",
                $"A binding sends '{capability}' to this connection, but {LowerFirst(support.Reason!)} The binding is skipped.");
        }

        if (accountRefusal is not null)
            return ("BoundToUnavailableAccount", $"{accountRefusal} The binding is skipped.");

        if (boundCount == 0)
        {
            return ("NotBound",
                "No enabled binding sends this capability to the connection, so it is never selected for it.");
        }

        // The router gates a request that names an account unless the binding is for an account.
        if (policy.RequireExplicitBinding && ProviderSafetyModes.IsAccountCapability(capability) && accountScopedCount == 0)
        {
            return ("NeedsAccountScopedBinding",
                $"The policy for '{capability}' requires a binding for a specific account. The bindings here are not account-specific, so a request for an account is not routed.");
        }

        if (policy.RequireProductionReady && !connection.ProductionReady)
        {
            return ("NotProductionReady",
                $"The policy for '{capability}' requires a production-ready connection, and this one is not marked production ready.");
        }

        return ("Configured", boundCount == 1
            ? "One enabled binding sends this capability to the connection. A binding applies only to requests within its own scope."
            : $"{boundCount} enabled bindings send this capability to the connection. A binding applies only to requests within its own scope.");
    }

    private static string LowerFirst(string value)
        => value.Length == 0 ? value : char.ToLowerInvariant(value[0]) + value[1..];
}
