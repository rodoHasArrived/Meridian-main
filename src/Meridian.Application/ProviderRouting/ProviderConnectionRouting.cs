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
    internal const string BindingNotes = "Added from connection setup.";
    private const string NotBound = "NotBound";
    private const int PriorityStep = 10;

    public static ProviderConnectionCapabilityReportDto Describe(
        AppConfig cfg, ProviderConnectionConfig connection, ProviderConnectionCapabilityReportDto report)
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
        var backup = effective.Any(binding => binding.Enabled
            && (binding.FailoverConnectionIds ?? []).Contains(connection.ConnectionId, StringComparer.OrdinalIgnoreCase));
        return report with { Capabilities = rows, Routing = Summarize(connection, rows, backup) };
    }

    /// <summary>
    /// A binding for one capability, limited to the connection's own scope and ranked after every
    /// binding the capability already has, so it takes no request from an equally specific one.
    /// </summary>
    public static ProviderBindingConfig NewBinding(
        ProviderConnectionConfig connection, ProviderCapabilityKind capability, IEnumerable<ProviderBindingConfig> existing)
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
            Notes: BindingNotes);
    }

    private static string? RefusalFor(
        ProviderConnectionCapabilityRowDto row,
        ProviderConnectionConfig connection,
        IReadOnlyList<ProviderBindingConfig> configured,
        IReadOnlyList<ProviderBindingConfig> effective)
    {
        if (row.SendsInstructions)
            return "This capability sends instructions to the institution, so setup does not route it.";
        if (row.RequiresProductionReady && !connection.ProductionReady)
            return "The policy requires a production-ready connection, and this one is not marked production ready.";
        if (row.RequiresExplicitBinding && row.IsAccountCapability && connection.Scope?.AccountId is null)
            return "The policy requires a binding for one fund account, and this connection is not limited to one.";
        var capability = Enum.Parse<ProviderCapabilityKind>(row.Capability);
        if (configured.Any(binding => binding.Capability == capability
                && string.Equals(binding.ConnectionId, connection.ConnectionId, StringComparison.OrdinalIgnoreCase)))
            return "A binding for this capability is retained but turned off. Turn it back on instead of adding another.";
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
        ProviderConnectionConfig connection, IReadOnlyList<ProviderConnectionCapabilityRowDto> rows, bool backup)
    {
        if (!connection.Enabled)
            return new("Disabled", "The connection is disabled, so nothing is routed to it.");
        if (rows.Any(static row => row.State == "Configured"))
            return new("Routed", "At least one capability is routed to this connection.");
        if (backup)
            return new("BackupOnly", "No capability is routed to this connection directly. Another connection's binding lists it as a backup.");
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
