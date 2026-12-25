using Meridian.Contracts.Api;
using Meridian.Core.Config;
using Meridian.ProviderSdk;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// Says whether a saved connection is routed at all, and which of its unbound capabilities setup may
/// bind. Saving a connection binds nothing, so without this a saved, tested connection looks finished
/// while the router never selects it.
/// </summary>
internal static class ProviderConnectionRouting
{
    private const string NotBound = "NotBound";
    private const int PriorityStep = 10;

    public static ProviderConnectionCapabilityReportDto Describe(
        AppConfig cfg, ProviderConnectionConfig connection, ProviderConnectionCapabilityReportDto report,
        Func<string, IProviderFamilyAdapter?> adapterFor)
    {
        var configured = ProviderRoutingConfigExtensions.GetSection(cfg).Bindings ?? [];
        var effective = ProviderRoutingConfigExtensions.GetEffectiveBindings(cfg);
        var rows = report.Capabilities.Select(row =>
        {
            if (row.State != NotBound)
                return row;
            var refusal = RefusalFor(row, connection, configured, effective);
            return row with { CanBind = refusal is null, BindNote = refusal ?? BindEffect(connection) };
        }).ToArray();
        // The router sees only this owner's connections, so nobody else's binding counts here either.
        var visible = connection.TenantId is { } tenant
            ? ManifestConnectionLinkService.OwnedBy(cfg, tenant).ToDictionary(static owned => owned.ConnectionId, StringComparer.OrdinalIgnoreCase)
            : [];
        return report with
        {
            Capabilities = rows,
            Routing = Summarize(cfg, connection, rows, effective, visible, adapterFor),
            Bindings = ProviderConnectionBindings.Describe(cfg, connection, visible)
        };
    }

    /// <summary>
    /// True when the router could select the connection as a backup: the primary is one it can see and
    /// use, the policy lets this backup stand in for it, and this connection offers the capability.
    /// </summary>
    private static bool IsUsableBackup(
        AppConfig cfg,
        ProviderConnectionConfig connection,
        ProviderBindingConfig binding,
        IReadOnlyDictionary<string, ProviderConnectionConfig> visible,
        Func<string, IProviderFamilyAdapter?> adapterFor)
    {
        if (!binding.Enabled
            || !(binding.FailoverConnectionIds ?? []).Contains(connection.ConnectionId, StringComparer.OrdinalIgnoreCase)
            || !visible.TryGetValue(binding.ConnectionId, out var primary)
            || !Offers(primary)
            || ProviderBindingAccounts.RefusalFor(binding, primary) is not null
            || !Offers(connection))
            return false;

        var policy = ProviderRoutingConfigExtensions.GetEffectivePolicies(cfg)
            .Where(candidate => candidate.Capability == binding.Capability)
            .Select(ProviderRoutingMapper.ToPolicy)
            .FirstOrDefault() ?? ProviderSafetyPolicy.DefaultFor(binding.Capability);
        policy = policy with { Mode = ProviderFailoverEligibility.ResolveEffectiveMode(binding.Capability, policy.Mode, binding.SafetyModeOverride) };
        return ProviderFailoverEligibility.Evaluate(binding, primary, visible, policy)
            .Any(backup => backup.IsEligible && string.Equals(backup.BackupConnectionId, connection.ConnectionId, StringComparison.OrdinalIgnoreCase));

        bool Offers(ProviderConnectionConfig candidate)
            => candidate.Enabled && ProviderConnectionCapabilitySupport
                .Evaluate(candidate, adapterFor(candidate.ProviderFamilyId), binding.Capability).IsSupported;
    }

    /// <summary>
    /// A binding for one capability, limited to the connection's own scope and ranked after every
    /// binding the capability already has, so it takes no request from an equally specific one. Account
    /// data also names the external account, so an account turned on later is never read in its place.
    /// </summary>
    public static ProviderBindingConfig NewBinding(
        ProviderConnectionConfig connection, ProviderCapabilityKind capability, IEnumerable<ProviderBindingConfig> existing, string actor)
    {
        var last = existing.Where(binding => binding.Capability == capability)
            .Select(static binding => (long)binding.Priority).DefaultIfEmpty(100 - PriorityStep).Max();
        var scope = connection.Scope ?? new ProviderConnectionScope();
        return new(
            BindingId: Guid.NewGuid().ToString("N"),
            Capability: capability,
            ConnectionId: connection.ConnectionId,
            Target: new(scope.Workspace, scope.FundProfileId, scope.EntityId, scope.SleeveId, scope.VehicleId, scope.AccountId),
            Priority: (int)Math.Min(int.MaxValue, last + PriorityStep),
            Notes: $"Added from connection setup by {actor}.")
        {
            ExternalAccountId = IsForOneAccount(capability) && ProviderConnectionAccounts.Of(connection).Where(static account => account.Enabled).ToArray() is [var only]
                ? only.ExternalAccountId.Trim()
                : null
        };
    }

    private static bool IsForOneAccount(ProviderCapabilityKind capability)
        => capability is ProviderCapabilityKind.ReconciliationFeed || ProviderSafetyModes.IsAccountCapability(capability);

    private static string? RefusalFor(
        ProviderConnectionCapabilityRowDto row,
        ProviderConnectionConfig connection,
        IReadOnlyList<ProviderBindingConfig> configured,
        IReadOnlyList<ProviderBindingConfig> effective)
    {
        var capability = Enum.Parse<ProviderCapabilityKind>(row.Capability);
        if (row.SendsInstructions)
            return "This capability sends instructions to the institution, so setup does not route it.";
        if (capability is ProviderCapabilityKind.OrderPreview or ProviderCapabilityKind.OrderStatus)
            return "This capability is part of order handling, so setup does not route it.";
        if (row.RequiresProductionReady && !connection.ProductionReady)
            return "The policy requires a production-ready connection, and this one is not marked production ready.";
        // The router gives a fund account's reconciliation to any matching binding, so a wider one would
        // report an account held elsewhere as covered. No policy setting makes that safe.
        var reconciles = capability is ProviderCapabilityKind.ReconciliationFeed;
        if (reconciles && connection.Scope?.AccountId is null)
            return "This connection is not limited to one fund account, so other accounts would be reported as covered by it.";
        if (row.RequiresExplicitBinding && row.IsAccountCapability && connection.Scope?.AccountId is null)
            return "The policy requires a binding for one fund account, and this connection is not limited to one.";
        if (IsForOneAccount(capability) && ProviderConnectionAccounts.Of(connection).Count(static account => account.Enabled) > 1)
            return "This connection syncs more than one account, and a binding made here cannot say which one it is for.";
        if (configured.Any(binding => binding.Capability == capability
                && string.Equals(binding.ConnectionId, connection.ConnectionId, StringComparison.OrdinalIgnoreCase)))
            return "A binding for this capability is retained but turned off. Turn it back on, or remove it first.";
        // The host's default source is a synthesized binding that disappears as soon as any binding for
        // the capability is retained, so adding one here would silently replace that default.
        if (!configured.Any(binding => binding.Capability == capability) && effective.Any(binding => binding.Capability == capability))
            return "The host's default data source serves this capability, and a binding here would replace it.";
        return null;
    }

    private static string BindEffect(ProviderConnectionConfig connection)
        => (connection.Scope ?? new ProviderConnectionScope()).IsGlobal
            ? "Ranked after any connection that already serves this capability."
            : "Limited to this connection's own scope. For requests in that scope it is preferred over a connection with a wider binding.";

    private static ProviderConnectionRoutingDto Summarize(
        AppConfig cfg,
        ProviderConnectionConfig connection,
        IReadOnlyList<ProviderConnectionCapabilityRowDto> rows,
        IReadOnlyList<ProviderBindingConfig> effective,
        IReadOnlyDictionary<string, ProviderConnectionConfig> visible,
        Func<string, IProviderFamilyAdapter?> adapterFor)
    {
        if (!connection.Enabled)
            return new("Disabled", "The connection is disabled, so nothing is routed to it.");
        var bound = rows.Where(static row => row.State == "Configured").Select(static row => row.Capability).ToHashSet(StringComparer.Ordinal);
        if (bound.Count > 0)
        {
            // Which one a request reaches depends on that request, so the others are named, not ranked.
            var others = effective.Where(binding => binding.Enabled && bound.Contains(binding.Capability.ToString())
                    && !string.Equals(binding.ConnectionId, connection.ConnectionId, StringComparison.OrdinalIgnoreCase)
                    && visible.TryGetValue(binding.ConnectionId, out var other) && other.Enabled
                    && ProviderBindingAccounts.RefusalFor(binding, other) is null)
                .Select(binding => visible[binding.ConnectionId].DisplayName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return new("Bound", others.Length == 0
                ? "At least one capability is bound to this connection."
                : $"At least one capability is bound to this connection, but these are bound for the same capability and may be used first: {string.Join(", ", others)}. The closest matching limit wins, then the lowest priority number.");
        }

        if (effective.Any(binding => IsUsableBackup(cfg, connection, binding, visible, adapterFor)))
            return new("BackupOnly", "No capability is bound to this connection directly. It can stand in as a backup for another connection.");
        if (rows.Any(static row => row.EnabledBindingCount > 0))
            return new("Blocked", "This connection has bindings, but none of them can be used as configured. The capability list says why.");
        if (!rows.Any(static row => row.State is NotBound or "BlockedByConnectionMode"))
            return new("NothingToRoute", "This connection offers no capability that needs routing.");
        // Account sync resolves a connection from its fund-account link and never reads a binding.
        return new("NotRouted", connection.ConnectionType is ProviderConnectionType.Brokerage
            ? "The connection is saved, but no binding routes anything to it, so the router never selects it. Account sync does not need a binding; it follows the linked fund account."
            : "The connection is saved, but no binding routes anything to it, so the router never selects it.");
    }
}
