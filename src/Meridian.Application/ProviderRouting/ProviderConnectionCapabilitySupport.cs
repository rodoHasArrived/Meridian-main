using Meridian.Core.Config;
using Meridian.ProviderSdk;

namespace Meridian.Application.ProviderRouting;

/// <summary>Why a connection is, or is not, taken to offer a capability.</summary>
public enum ProviderCapabilitySupportBasis : byte
{
    /// <summary>Neither the provider family nor the connection type offers the capability.</summary>
    NotSupported = 0,

    /// <summary>The provider family's adapter registered the capability.</summary>
    DeclaredByAdapter = 1,

    /// <summary>
    /// No adapter registered the capability; it is assumed because of the connection's type
    /// (brokerage, bank, custodian, data vendor). Nothing in the runtime vouches for it.
    /// </summary>
    AssumedFromConnectionType = 2,

    /// <summary>The connection was created from a template that did not request the capability.</summary>
    NotRequestedByTemplate = 3,

    /// <summary>
    /// The connection offers the capability but its mode forbids using it, for example order
    /// execution on a read-only connection.
    /// </summary>
    RefusedByConnectionMode = 4
}

/// <summary>The outcome of asking whether one connection offers one capability.</summary>
public readonly record struct ProviderCapabilitySupportEvaluation(
    ProviderCapabilitySupportBasis Basis,
    string? Reason)
{
    public bool IsSupported => Basis is ProviderCapabilitySupportBasis.DeclaredByAdapter
        or ProviderCapabilitySupportBasis.AssumedFromConnectionType;
}

/// <summary>
/// The single rule for whether a connection offers a capability. The router and the operator's
/// capability report both read it, so the report cannot describe something the router would not do.
/// </summary>
public static class ProviderConnectionCapabilitySupport
{
    /// <summary>
    /// Capabilities that send an instruction to the institution. The router never selects a
    /// connection whose mode is read-only or research for one, whatever the adapter or connection
    /// type says. This governs routing only; it is not the order gateway's own control.
    /// </summary>
    public static bool IsInstructionCapability(ProviderCapabilityKind capability)
        => capability is ProviderCapabilityKind.OrderExecution;

    /// <summary>True when the connection's mode allows instructions to be sent to the institution.</summary>
    public static bool ModeAllowsInstructions(ProviderConnectionMode mode)
        => mode is ProviderConnectionMode.Paper or ProviderConnectionMode.Live;

    public static ProviderCapabilitySupportEvaluation Evaluate(
        ProviderConnectionConfig connection,
        IProviderFamilyAdapter? adapter,
        ProviderCapabilityKind capability)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (connection.SetupTemplate is { } template && (!connection.Enabled ||
            !template.RequestedCapabilities.Any(request => request.Capability == capability.ToString())))
        {
            return new(ProviderCapabilitySupportBasis.NotRequestedByTemplate,
                connection.Enabled
                    ? $"The template this connection was created from did not request '{capability}'."
                    : "The connection is disabled.");
        }

        var basis = EvaluateOffer(connection, adapter, capability);
        if (basis is ProviderCapabilitySupportBasis.NotSupported)
        {
            return new(basis, $"Provider family '{connection.ProviderFamilyId}' does not support capability '{capability}'.");
        }

        if (IsInstructionCapability(capability) && !ModeAllowsInstructions(connection.ConnectionMode))
        {
            return new(ProviderCapabilitySupportBasis.RefusedByConnectionMode,
                $"Connection '{connection.ConnectionId}' is in {connection.ConnectionMode} mode; '{capability}' requires a Paper or Live connection.");
        }

        return new(basis, null);
    }

    private static ProviderCapabilitySupportBasis EvaluateOffer(
        ProviderConnectionConfig connection,
        IProviderFamilyAdapter? adapter,
        ProviderCapabilityKind capability)
    {
        if (adapter?.SupportsCapability(capability) == true)
            return ProviderCapabilitySupportBasis.DeclaredByAdapter;

        // Legacy family catalogs describe market-data capabilities, not account relationships.
        // Preserve the bounded Brokerage/Bank/Custodian compatibility below even for cataloged
        // families, while a known market-data family's negative report remains authoritative.
        if (adapter is not null && connection.ConnectionType is not
            (ProviderConnectionType.Brokerage or ProviderConnectionType.Bank or ProviderConnectionType.Custodian))
            return ProviderCapabilitySupportBasis.NotSupported;

        var assumed = connection.ConnectionType switch
        {
            ProviderConnectionType.Brokerage => capability is
                ProviderCapabilityKind.OrderExecution or
                ProviderCapabilityKind.ExecutionHistory or
                ProviderCapabilityKind.AccountBalances or
                ProviderCapabilityKind.AccountPositions or
                ProviderCapabilityKind.ReconciliationFeed,

            ProviderConnectionType.Bank => capability is
                ProviderCapabilityKind.CashTransactions or
                ProviderCapabilityKind.BankStatements or
                ProviderCapabilityKind.AccountBalances or
                ProviderCapabilityKind.ReconciliationFeed,

            ProviderConnectionType.Custodian => capability is
                ProviderCapabilityKind.AccountPositions or
                ProviderCapabilityKind.ExecutionHistory or
                ProviderCapabilityKind.ReconciliationFeed,

            ProviderConnectionType.DataVendor or ProviderConnectionType.Exchange => capability is
                ProviderCapabilityKind.RealtimeMarketData or
                ProviderCapabilityKind.HistoricalBars or
                ProviderCapabilityKind.HistoricalTrades or
                ProviderCapabilityKind.HistoricalQuotes or
                ProviderCapabilityKind.SymbolSearch or
                ProviderCapabilityKind.ReferenceData or
                ProviderCapabilityKind.SecurityMasterSeed or
                ProviderCapabilityKind.CorporateActions or
                ProviderCapabilityKind.FactorSchedule or
                ProviderCapabilityKind.OptionsChain,

            _ => false
        };

        return assumed
            ? ProviderCapabilitySupportBasis.AssumedFromConnectionType
            : ProviderCapabilitySupportBasis.NotSupported;
    }
}
