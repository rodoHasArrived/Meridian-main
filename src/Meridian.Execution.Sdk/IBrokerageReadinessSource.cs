namespace Meridian.Execution.Sdk;

[Flags]
public enum BrokerageReadinessEvidence
{
    None = 0,
    AccountIdentity = 1,
    TradingRestrictions = 2,
    CashEquityAndBuyingPower = 4,
    ValuedPositions = 8,
    OpenOrderReconciliation = 16
}

/// <summary>
/// Describes the evidence a gateway can supply, never an authorization to trade.
/// The current shared risk model covers USD equities and optionally OCC options.
/// Providers normalize account state to active and report both block flags explicitly.
/// Asset codes are compared exactly. Omit the option code when contract terms are unsupported.
/// </summary>
public sealed record BrokerageReadinessContract(string ProviderId, BrokerageReadinessEvidence Evidence,
    string EquityAssetCode, string? OptionAssetCode = null)
{
    /// <summary>
    /// AccountBlocked predates nullable flags and defaults to false. Set this snapshot attribute
    /// to "true" only when the broker supplied the account block flag on this read.
    /// </summary>
    public const string AccountBlockReportedAttribute = "accountBlockReported";

    public const BrokerageReadinessEvidence Required = BrokerageReadinessEvidence.AccountIdentity |
        BrokerageReadinessEvidence.TradingRestrictions | BrokerageReadinessEvidence.CashEquityAndBuyingPower |
        BrokerageReadinessEvidence.ValuedPositions | BrokerageReadinessEvidence.OpenOrderReconciliation;

    public bool Supports(string? providerId) =>
        (Evidence & Required) == Required && !string.IsNullOrWhiteSpace(providerId) &&
        string.Equals(providerId, ProviderId, StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(EquityAssetCode) && (OptionAssetCode is null ||
            (!string.IsNullOrWhiteSpace(OptionAssetCode) && OptionAssetCode != EquityAssetCode));

    /// <summary>Account identifiers are opaque and case-sensitive unless the provider explicitly specifies otherwise.</summary>
    public bool AccountIdsIgnoreCase { get; init; }

    /// <summary>Only legacy hosts that already bound their verified session through account configuration opt in.</summary>
    public bool SupportsLegacyLinks { get; init; }

    public bool SameAccount(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && string.Equals(left, right,
            AccountIdsIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Exact adapter label used only when the separate transfer-block flag is set.</summary>
    public string? TransferOnlyRestriction { get; init; }

    public bool HasUnresolvedRestrictions(BrokerageAccountSnapshotDto account) =>
        account.Restrictions?.Any(restriction => !account.TransfersBlocked ||
            string.IsNullOrWhiteSpace(TransferOnlyRestriction) || restriction != TransferOnlyRestriction) == true;

    public bool IsOption(string? code) => OptionAssetCode is not null && OptionAssetCode == code;
}

/// <summary>
/// Explicit opt-in on an execution gateway with verified IBrokerageConnectionState. A read-only portfolio adapter has no live authority.
/// Reads must still pass the host's independent identity, scope, freshness and reconciliation checks.
/// </summary>
public interface IBrokerageReadinessSource : IBrokeragePortfolioSync
{
    BrokerageReadinessContract? ReadinessContract { get; }
}
