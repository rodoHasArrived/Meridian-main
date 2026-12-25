using Meridian.Contracts.Api;
using Meridian.Contracts.Integrations;
using Meridian.Core.Config;
using Meridian.ProviderSdk;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// Groups the connections a tenant owns by the institution each one states, and reports what the
/// group is configured to do: which accounts are reached, which capability comes from which
/// connection, which listed backups the routing policy would actually use, and whether the running
/// host uses each connection. It reads retained configuration, the adapter catalog and the adapters
/// already running. It contacts no institution and reports no balance,
/// holding, entitlement or health.
/// </summary>
public sealed class ProviderInstitutionRelationshipService
{
    internal const string NotStatedLabel = "Institution not stated";

    internal const string ScopeNote =
        "This is Meridian's configuration, grouped by the institution stated on each connection. It is not evidence of what the institution permits, holds or owes, and it does not show whether a connection is reachable now.";

    internal const string NotStatedNote =
        "These connections state no institution. They are listed together for convenience only: nothing treats them as one counterparty, and none can be a same-institution backup.";

    internal const string ManifestNote =
        "Connections marked as set up through an integration manifest import records on their own path. Provider routing never selects them, and they cannot be backups.";

    internal const string BackupNote =
        "A backup that the policy allows is still used only when it is enabled, offers the capability and matches the request's own scope.";

    private readonly UI.ConfigStore _store;
    private readonly IProviderFamilyCatalogService _catalog;
    private readonly TimeProvider _time;
    private readonly ProviderConnectionRuntimeService? _runtime;
    private readonly IProviderIntegrationManifestStore? _manifests;

    public ProviderInstitutionRelationshipService(
        UI.ConfigStore store,
        IProviderFamilyCatalogService catalog,
        TimeProvider? timeProvider = null,
        ProviderConnectionRuntimeService? runtime = null,
        IProviderIntegrationManifestStore? manifests = null)
    {
        _store = store;
        _catalog = catalog;
        _time = timeProvider ?? TimeProvider.System;
        _runtime = runtime;
        _manifests = manifests;
    }

    /// <summary>Reports every institution relationship retained for the authorized tenant.</summary>
    public async Task<IReadOnlyList<ProviderInstitutionRelationshipDto>> GetRelationshipsForTenantAsync(
        string tenantId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ct.ThrowIfCancellationRequested();
        var tenant = tenantId.Trim();

        var cfg = _store.Load();
        var section = ProviderRoutingConfigExtensions.GetSection(cfg);
        var connections = ManifestConnectionLinkService.OwnedBy(cfg, tenant);
        var manifests = await ManifestConnectionReports.ReadAsync(_manifests, tenant, connections.Length > 0, ct).ConfigureAwait(false);
        if (connections.Length == 0 && manifests is not { Count: > 0 })
            return [];

        var byId = connections.ToDictionary(connection => connection.ConnectionId, StringComparer.OrdinalIgnoreCase);
        var bindings = ProviderRoutingConfigExtensions.GetEffectiveBindings(cfg)
            .Where(binding => binding.Enabled && byId.ContainsKey(binding.ConnectionId))
            .ToArray();
        var configuredPolicies = (section.Policies ?? []).Select(policy => policy.Capability).ToHashSet();
        var policies = ProviderRoutingConfigExtensions.GetEffectivePolicies(cfg)
            .GroupBy(policy => policy.Capability)
            .ToDictionary(group => group.Key, group => ProviderRoutingMapper.ToPolicy(group.First()));
        var retired = (section.RetiredConnections ?? [])
            .Where(connection => string.Equals(connection.TenantId, tenant, StringComparison.Ordinal))
            .ToArray();
        var adapters = new Dictionary<string, IProviderFamilyAdapter?>(StringComparer.OrdinalIgnoreCase);
        var now = _time.GetUtcNow();

        IProviderFamilyAdapter? GetAdapter(string familyId)
        {
            if (!adapters.TryGetValue(familyId, out var adapter))
            {
                adapter = _catalog.GetFamily(familyId);
                adapters[familyId] = adapter;
            }

            return adapter;
        }

        var manifestReports = (manifests ?? [])
            .Select(connection => ManifestConnectionReports.Build(connection, byId, policies, configuredPolicies))
            .OrderBy(report => report.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(report => report.ConnectionId, StringComparer.Ordinal)
            .ToArray();
        var groups = connections
            .GroupBy(connection => ProviderInstitutionIdentity.NormalizeKey(connection.InstitutionId), StringComparer.Ordinal)
            .Select(group => (group.Key, Members: group.ToArray()))
            .ToList();
        // A manifest names a provider, not an institution. A linked connection takes the institution of
        // the routed connection it is linked to; the others join the group that states none.
        var manifestGroups = manifestReports.ToLookup(report => report.RoutingConnectionId is { } linked
            ? ProviderInstitutionIdentity.NormalizeKey(byId[linked].InstitutionId)
            : null);
        if (manifestGroups[null].Any() && groups.All(group => group.Key is not null))
            groups.Add((null, []));

        var relationships = groups
            .Select(group =>
            {
                ct.ThrowIfCancellationRequested();
                var relationship = Build(group.Key, group.Members, manifestGroups[group.Key].ToArray(), byId, bindings, policies, configuredPolicies, retired, GetAdapter, now,
                    connection => _runtime?.Describe(cfg, connection));
                return manifests is null
                    ? relationship with { Notes = [.. relationship.Notes, ManifestConnectionReports.UnreadableNote] }
                    : relationship;
            })
            // Stated institutions by name; the group that states none goes last.
            .OrderBy(relationship => relationship.InstitutionStated ? 0 : 1)
            .ThenBy(relationship => relationship.InstitutionLabel, StringComparer.OrdinalIgnoreCase)
            .ThenBy(relationship => relationship.InstitutionKey, StringComparer.Ordinal)
            .ToArray();
        return relationships;
    }

    private static ProviderInstitutionRelationshipDto Build(
        string? key,
        ProviderConnectionConfig[] members,
        IReadOnlyList<ProviderConnectionCapabilityReportDto> manifestReports,
        IReadOnlyDictionary<string, ProviderConnectionConfig> ownedById,
        IReadOnlyList<ProviderBindingConfig> enabledBindings,
        IReadOnlyDictionary<ProviderCapabilityKind, ProviderSafetyPolicy> policies,
        IReadOnlySet<ProviderCapabilityKind> configuredPolicies,
        IReadOnlyList<ProviderConnectionConfig> retired,
        Func<string, IProviderFamilyAdapter?> getAdapter,
        DateTimeOffset now,
        Func<ProviderConnectionConfig, IReadOnlyList<ProviderConnectionRuntimePathDto>?> describeRuntime)
    {
        var stated = key is not null;
        members = members
            .OrderBy(connection => connection.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(connection => connection.ConnectionId, StringComparer.Ordinal)
            .ToArray();
        var variants = members
            .Select(connection => ProviderInstitutionIdentity.NormalizeLabel(connection.InstitutionId))
            .Where(label => label is not null)
            .Select(label => label!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(label => label, StringComparer.Ordinal)
            .ToArray();

        var connectionRows = members
            .Select(connection => new ProviderInstitutionConnectionDto(
                connection.ConnectionId,
                connection.DisplayName,
                connection.ProviderFamilyId,
                connection.ConnectionType.ToString(),
                connection.ConnectionMode.ToString(),
                connection.Enabled,
                connection.ProductionReady,
                NormalizeOptional(connection.ExternalAccountId),
                NormalizeOptional(connection.CredentialEnvironment),
                ProviderInstitutionIdentity.NormalizeLabel(connection.InstitutionId),
                describeRuntime(connection)))
            .Concat(manifestReports.Select(report => new ProviderInstitutionConnectionDto(
                report.ConnectionId, report.DisplayName, report.ProviderFamilyId, report.ConnectionType, report.ConnectionMode,
                report.Enabled, report.ProductionReady, ExternalAccountId: null, CredentialEnvironment: null)
            { Source = report.Source, RoutingConnectionId = report.RoutingConnectionId }))
            .ToArray();

        // Without a stated institution two equal account numbers are not known to be one account.
        var accounts = !stated
            ? []
            : members
                .SelectMany(connection => ProviderConnectionAccounts.Of(connection)
                    .Select(account => (Account: account.ExternalAccountId.Trim(), Connection: connection)))
                .GroupBy(row => (row.Account,
                    Environment: NormalizeOptional(row.Connection.CredentialEnvironment)?.ToLowerInvariant()
                        ?? (row.Connection.ConnectionMode is ProviderConnectionMode.Paper ? "paper" : null)),
                    row => row.Connection)
                // An explicit shared label cannot reconcile contradictory paper and live modes.
                .SelectMany(group =>
                {
                    var mixed = group.Any(row => row.ConnectionMode == ProviderConnectionMode.Paper) &&
                        group.Any(row => row.ConnectionMode == ProviderConnectionMode.Live);
                    return group.GroupBy(row => (group.Key.Account, group.Key.Environment,
                        Mode: mixed ? row.ConnectionMode : (ProviderConnectionMode?)null));
                })
                .OrderBy(group => group.Key.Account, StringComparer.Ordinal)
                .ThenBy(group => group.Key.Environment, StringComparer.Ordinal)
                .ThenBy(group => group.Key.Mode)
                .Select(group => new ProviderInstitutionAccountDto(
                    group.Key.Account,
                    group.Key.Environment,
                    group.Select(connection => connection.ConnectionId).ToArray()))
                .ToArray();

        var capabilitySources = new SortedDictionary<ProviderCapabilityKind, List<ProviderInstitutionCapabilitySourceDto>>();
        var reports = members
            .Select(connection => ProviderConnectionCapabilityService.BuildReport(
                connection, getAdapter(connection.ProviderFamilyId), enabledBindings, policies, configuredPolicies, certification: null, now))
            .Concat(manifestReports);
        foreach (var report in reports)
        {
            foreach (var row in report.Capabilities)
            {
                // A connection that does not offer a capability is not a source of it.
                if (row.State == ProviderConnectionCapabilityService.NotOfferedState)
                    continue;

                var capability = Enum.Parse<ProviderCapabilityKind>(row.Capability);
                if (!capabilitySources.TryGetValue(capability, out var sources))
                    capabilitySources[capability] = sources = [];
                sources.Add(new ProviderInstitutionCapabilitySourceDto(
                    report.ConnectionId, NormalizeOptional(report.ExternalAccountId), row.Support, row.State)
                { Source = report.Source });
            }
        }

        var capabilities = capabilitySources
            .Select(pair => new ProviderInstitutionCapabilityDto(
                pair.Key.ToString(),
                ProviderSafetyModes.IsAccountCapability(pair.Key),
                ProviderConnectionCapabilitySupport.IsInstructionCapability(pair.Key),
                pair.Value))
            .ToArray();

        var memberIds = members.Select(connection => connection.ConnectionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var backups = enabledBindings
            .Where(binding => memberIds.Contains(binding.ConnectionId) && binding.FailoverConnectionIds is { Length: > 0 })
            .OrderBy(binding => binding.Capability)
            .ThenBy(binding => binding.Priority)
            .ThenBy(binding => binding.BindingId, StringComparer.Ordinal)
            .SelectMany(binding => DescribeBackups(binding, ownedById, policies, getAdapter))
            .ToArray();

        var observations = new List<string>();
        if (variants.Length > 1)
        {
            observations.Add(
                $"The institution is written {variants.Length} ways ({string.Join(", ", variants.Select(variant => $"'{variant}'"))}). They differ only in case or spacing and compare as one institution.");
        }

        if (stated)
        {
            foreach (var account in accounts.Where(account => account.ConnectionIds.Count > 1))
            {
                observations.Add(
                    $"Account '{account.ExternalAccountId}' is reached through {account.ConnectionIds.Count} connections ({string.Join(", ", account.ConnectionIds)}). It is one account, not {account.ConnectionIds.Count}.");
            }

            var paper = members.Any(connection => connection.ConnectionMode is ProviderConnectionMode.Paper);
            var live = members.Any(connection => connection.ConnectionMode is ProviderConnectionMode.Live);
            if (paper && live)
                observations.Add("Paper and live connections are both configured here. They are never backups for each other.");

            var unnamed = members.Count(connection => NormalizeOptional(connection.ExternalAccountId) is null);
            if (unnamed > 0)
            {
                observations.Add(unnamed == 1
                    ? "One connection names no external account, so it is not known which account it reaches."
                    : $"{unnamed} connections name no external account, so it is not known which accounts they reach.");
            }
        }

        var notes = new List<string> { ScopeNote };
        if (!stated)
            notes.Add(NotStatedNote);
        if (manifestReports.Count > 0)
            notes.Add(ManifestNote);
        if (backups.Length > 0)
            notes.Add(BackupNote);

        return new ProviderInstitutionRelationshipDto(
            InstitutionKey: key,
            InstitutionLabel: stated
                // The first spelling in ordinal order is stable across reloads and requests.
                ? variants[0]
                : NotStatedLabel,
            InstitutionStated: stated,
            LabelVariants: variants,
            Connections: connectionRows,
            ExternalAccounts: accounts,
            Capabilities: capabilities,
            Backups: backups,
            RetiredConnectionCount: stated
                ? retired.Count(connection => string.Equals(
                    ProviderInstitutionIdentity.NormalizeKey(connection.InstitutionId), key, StringComparison.Ordinal))
                : retired.Count(connection => ProviderInstitutionIdentity.NormalizeKey(connection.InstitutionId) is null),
            Observations: observations,
            Notes: notes);
    }

    private static IEnumerable<ProviderInstitutionBackupDto> DescribeBackups(
        ProviderBindingConfig binding,
        IReadOnlyDictionary<string, ProviderConnectionConfig> ownedById,
        IReadOnlyDictionary<ProviderCapabilityKind, ProviderSafetyPolicy> policies,
        Func<string, IProviderFamilyAdapter?> getAdapter)
    {
        var primary = ownedById[binding.ConnectionId];
        var policy = policies.TryGetValue(binding.Capability, out var configured)
            ? configured
            : ProviderSafetyPolicy.DefaultFor(binding.Capability);
        var mode = ProviderFailoverEligibility.ResolveEffectiveMode(binding.Capability, policy.Mode, binding.SafetyModeOverride);
        var effective = policy with { Mode = mode };

        // A listed backup that is not one of the tenant's own connections is never named, as in the
        // binding list: the tenant's route cannot use it and its identifier is not this tenant's to see.
        var owned = binding with
        {
            FailoverConnectionIds = (binding.FailoverConnectionIds ?? []).Where(ownedById.ContainsKey).ToArray()
        };

        foreach (var evaluation in ProviderFailoverEligibility.Evaluate(owned, primary, ownedById, effective))
        {
            var outcome = evaluation.Outcome.ToString();
            var reason = evaluation.Reason;
            var used = evaluation.IsEligible;
            // The router skips the whole binding, backups included, when its primary is disabled or
            // does not offer the capability.
            var primarySupport = ProviderConnectionCapabilitySupport.Evaluate(
                primary with { Enabled = true }, getAdapter(primary.ProviderFamilyId), binding.Capability);
            if (used && !primary.Enabled)
            {
                (outcome, reason, used) = ("PrimaryDisabled",
                    $"Connection '{primary.ConnectionId}' is disabled, so its binding and backups are not used.", false);
            }
            else if (used && ProviderBindingAccounts.RefusalFor(binding, primary) is { } accountRefusal)
            {
                (outcome, reason, used) = ("PrimaryAccountUnavailable", accountRefusal, false);
            }
            else if (used && !primarySupport.IsSupported)
            {
                (outcome, reason, used) = ("PrimaryDoesNotOfferCapability",
                    primarySupport.Reason ?? $"Connection '{primary.ConnectionId}' does not offer '{binding.Capability}'.", false);
            }

            if (used)
            {
                // The router also drops a backup that is disabled and one that does not offer the
                // capability. Those checks are repeated here so "eligible" is never shown for a backup
                // the router would skip for every request.
                var backup = ownedById[evaluation.BackupConnectionId];
                if (!backup.Enabled)
                {
                    (outcome, reason, used) = ("BackupDisabled",
                        $"Backup connection '{backup.ConnectionId}' is disabled.", false);
                }
                else
                {
                    var support = ProviderConnectionCapabilitySupport.Evaluate(
                        backup, getAdapter(backup.ProviderFamilyId), binding.Capability);
                    if (!support.IsSupported)
                    {
                        (outcome, reason, used) = ("BackupDoesNotOfferCapability",
                            support.Reason ?? $"Backup connection '{backup.ConnectionId}' does not offer '{binding.Capability}'.", false);
                    }
                    else if (policy.RequireProductionReady && !backup.ProductionReady)
                    {
                        (outcome, reason, used) = ("BackupNotProductionReady",
                            $"The policy for '{binding.Capability}' requires a production-ready connection, and backup '{backup.ConnectionId}' is not marked production ready.", false);
                    }
                }
            }

            yield return new ProviderInstitutionBackupDto(
                binding.BindingId,
                binding.Capability.ToString(),
                primary.ConnectionId,
                evaluation.BackupConnectionId,
                mode.ToString(),
                outcome,
                used,
                reason);
        }
    }
}
