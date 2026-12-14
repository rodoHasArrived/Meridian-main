using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

[JsonConverter(typeof(JsonStringEnumConverter<BrokerageDiscoveryStatusDto>))]
public enum BrokerageDiscoveryStatusDto
{
    Unavailable = 0,
    Success,
    NoVisibleAccounts,
    Partial,
    NotRegistered,
    InvalidResponse
}

/// <summary>
/// One scoped catalog read. The count includes only accounts the caller may see. Support means
/// an adapter is registered, and establishes neither account entitlement nor transaction authority.
/// </summary>
public sealed record BrokerageCatalogOutcomeDto(
    string ProviderId,
    BrokerageDiscoveryStatusDto Status,
    int AccountCount,
    bool PortfolioSupported,
    bool ActivitySupported);

/// <summary>
/// Discovery covers authorized links only. Completeness says whether each of those links could be
/// matched to a catalog entry. It does not attest to the freshness or completeness of a portfolio.
/// </summary>
public sealed record BrokerageAccountDiscoveryDto(
    IReadOnlyList<WorkstationBrokerageAccountDto> Accounts,
    IReadOnlyList<BrokerageCatalogOutcomeDto> Providers,
    int UnverifiedLinks,
    bool IsComplete);
