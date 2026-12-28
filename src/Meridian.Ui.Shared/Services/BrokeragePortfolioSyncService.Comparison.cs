using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Credentials;

namespace Meridian.Ui.Shared.Services;

public sealed partial class BrokeragePortfolioSyncService
{
    private static bool ComparisonProvider(string providerId) =>
        ProviderCredentialCatalog.Find(providerId) is { SnapshotOnly: true };

    // Local account visibility alone is insufficient. A fundless account, an unclaimed fund or
    // a later assignment must never move a prior comparison into a different tenant or company.
    internal static bool MatchesLinkOwner(WorkstationBrokerageAccountLinkDto link, string? tenantId, string? companyId)
    {
        if (!ComparisonProvider(link.ProviderId))
            return link.ComparisonScope is null;

        return link.ComparisonScope is { } owner && link.LinkId is { } id && id != Guid.Empty
            && !string.IsNullOrWhiteSpace(link.ConnectionId)
            && !string.IsNullOrWhiteSpace(tenantId) && !string.IsNullOrWhiteSpace(companyId)
            && owner.TenantId == tenantId && owner.CompanyId == companyId
            && owner.AccountId == link.FundAccountId.ToString("D") && owner.Basis == BrokerageBasis;
    }

    private static bool ConsistentComparison(FundAccountBrokerageSyncActivityDto projection)
    {
        if (!ComparisonProvider(projection.Link.ProviderId))
            return projection.Link.ComparisonScope is null && projection.Status.ComparisonAsOf is null
                && projection.AmountPassportSnapshot?.ComparisonOnly != true;

        if (projection.Link.ComparisonScope is not { } owner || projection.AccountState is not null
            || projection.Fills is not { Count: 0 } || projection.Orders is not { Count: 0 }
            || projection.CashTransactions is not { Count: 0 } || projection.CorporateActions is { Count: > 0 })
            return false;

        // A failed first attempt has an owner and an error but no observation or amount passport.
        if (projection.Status.ComparisonAsOf is not { } asOf)
            return projection.Status.Health == WorkstationBrokerageSyncHealth.Failed
                && projection.Status.PortfolioReceived is not true && projection.Status.LastSuccessfulSyncAt is null
                && projection.Positions is { Count: 0 } && projection.Balance is null
                && projection.AmountPassportSnapshot is null && projection.PortfolioRetrievedAt is null;

        return asOf != default && asOf == projection.PortfolioRetrievedAt
            && projection.AmountPassportSnapshot is { ComparisonOnly: true } passport
            && passport.Scope == owner && passport.AsOf == asOf;
    }
}
