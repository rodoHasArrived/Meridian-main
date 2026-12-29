using Meridian.Contracts.Integrations;

namespace Meridian.ProviderSdk;

/// <summary>
/// The one conversion from the capability names an integration manifest uses to
/// <see cref="ProviderCapabilityKind"/>. Saved manifests keep their own names: a manifest version is
/// identified by a digest over its content, so rewriting a name would orphan the evidence that cites it.
/// </summary>
public static class IntegrationCapabilityMap
{
    /// <summary>
    /// The canonical kind, or null when none means the same thing. <c>Accounts</c> is an account list
    /// rather than a balance or position, <c>MarketPrices</c> does not say whether prices are live or
    /// historical, and nothing canonical describes alerts or events. A caller must say so, not guess.
    /// </summary>
    public static ProviderCapabilityKind? ToCanonical(ProviderCapabilityKindDto capability) => capability switch
    {
        ProviderCapabilityKindDto.Balances => ProviderCapabilityKind.AccountBalances,
        ProviderCapabilityKindDto.Positions or ProviderCapabilityKindDto.Holdings => ProviderCapabilityKind.AccountPositions,
        ProviderCapabilityKindDto.Transactions => ProviderCapabilityKind.CashTransactions,
        ProviderCapabilityKindDto.TaxLots => ProviderCapabilityKind.TaxLots,
        ProviderCapabilityKindDto.SecurityReferenceData => ProviderCapabilityKind.ReferenceData,
        ProviderCapabilityKindDto.CorporateActions => ProviderCapabilityKind.CorporateActions,
        ProviderCapabilityKindDto.Documents => ProviderCapabilityKind.Documents,
        ProviderCapabilityKindDto.OrderPreview => ProviderCapabilityKind.OrderPreview,
        ProviderCapabilityKindDto.OrderPlacement => ProviderCapabilityKind.OrderExecution,
        ProviderCapabilityKindDto.OrderCancellation => ProviderCapabilityKind.OrderCancellation,
        ProviderCapabilityKindDto.OrderStatus => ProviderCapabilityKind.OrderStatus,
        ProviderCapabilityKindDto.Executions => ProviderCapabilityKind.ExecutionHistory,
        _ => null
    };
}
