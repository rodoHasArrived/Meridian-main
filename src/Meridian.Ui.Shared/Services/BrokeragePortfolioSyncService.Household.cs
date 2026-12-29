using System.Globalization;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;

namespace Meridian.Ui.Shared.Services;

public sealed partial class BrokeragePortfolioSyncService
{
    // Only the reported asset class establishes the lot unit. A symbol lookup can
    // resolve to the underlying equity of a derivative, and cannot supply its unit.
    private static string? HouseholdQuantityUnit(string provider, string? assetClass)
    {
        if (!SecurityAssetClassCatalog.TryGet(CatalogAssetClass(provider, assetClass), out var descriptor))
            return null;

        return descriptor.LotUnit switch
        {
            SecurityLotUnitKind.Shares => "shares",
            SecurityLotUnitKind.Contracts => "contracts",
            _ => null
        };
    }

    /// <summary>The catalog name of a provider's asset class, or the reported text when it is not mapped.</summary>
    internal static string? CatalogAssetClass(string provider, string? assetClass)
        => ProviderAssetClassCodeCatalog.TryResolveInput(provider, assetClass, out var code)
            || ProviderAssetClassCodeCatalog.TryResolveInput(ProviderAssetClassCodeProviders.Meridian, assetClass, out code)
                ? code.CatalogAssetClass : assetClass;

    private static bool MatchesHouseholdScope(
        FundAccountBrokerageSyncActivityDto projection, string? tenantId, string? companyId)
    {
        if (IsComparison(projection.Status))
            return projection.Status.ComparisonAsOf.HasValue && MatchesLinkOwner(projection.Link, tenantId, companyId)
                && ConsistentComparison(projection);

        // Older views have no passport. Their fund account still has to pass authorization.
        if (projection.AmountPassportSnapshot is null)
            return true;

        return projection.AmountPassportSnapshot.Scope is { } scope
            && scope.AccountId == projection.FundAccountId.ToString("D")
            && (tenantId is null || scope.TenantId == tenantId)
            && (companyId is null || scope.CompanyId == companyId);
    }

    private const string DuplicateLinkWarning =
        "Possible duplicate brokerage link. Check the account mappings and environment before combining balances.";

    private static bool UnknownEnvironment(string? environment) =>
        string.IsNullOrWhiteSpace(environment) || string.Equals(environment, "unknown", StringComparison.OrdinalIgnoreCase);

    private static bool HasMixedEnvironments(IEnumerable<BrokerageHouseholdAccountDto> group) =>
        group.Select(static account => account.Environment)
            .Where(static environment => !UnknownEnvironment(environment))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Skip(1).Any();

    // Compare only visible, active projections. A second connection can report the same holding.
    // An unknown environment cannot prove separation from any otherwise matching link.
    private static BrokerageHouseholdAccountDto[] MarkDuplicateHouseholdLinks(
        IReadOnlyList<BrokerageHouseholdAccountDto> accounts, IReadOnlyList<FundAccountBrokerageSyncActivityDto> projections)
    {
        var flagged = new HashSet<Guid>();
        var groups = projections.SelectMany(static projection =>
        {
            var link = projection.Link;
            var provider = NormalizeProviderId(link.ProviderId);
            // A provider may repeat the requested identifier among its aliases. It still represents one link.
            return (projection.AccountAliasDigests ?? [])
                .Where(static alias => !string.IsNullOrWhiteSpace(alias))
                .Append(HouseholdIdentityDigest(link.ProviderId, link.ExternalAccountId))
                .Distinct(StringComparer.Ordinal)
                .Select(digest => (Provider: provider, Digest: digest, Link: link));
        }).GroupBy(static row => (row.Provider, row.Digest), static row => row.Link);
        foreach (var group in groups)
        {
            if (group.Count() < 2)
                continue;

            if (group.Any(static account => UnknownEnvironment(account.Environment)))
            {
                flagged.UnionWith(group.Select(static account => account.FundAccountId));
                continue;
            }

            foreach (var environment in group.GroupBy(static account => account.Environment, StringComparer.OrdinalIgnoreCase))
            {
                if (environment.Count() > 1)
                    flagged.UnionWith(environment.Select(static account => account.FundAccountId));
            }
        }

        return accounts.Select(account => flagged.Contains(account.FundAccountId)
            ? account with { HasDuplicateLink = true, Warnings = [.. account.Warnings, DuplicateLinkWarning] }
            : account).ToArray();
    }

    private WorkstationFinancialValueDto BalanceValue(
        FundAccountBrokerageSyncActivityDto projection, decimal? amount, string basis)
        => SnapshotValue(projection, amount, basis, projection.Balance?.Currency, projection.Status.ComparisonAsOf ?? projection.AccountState?.ReportedAt);

    // Completeness belongs to the retained portfolio, not to the latest activity request.
    // Older projections can contain provider defaults and cannot substantiate a zero.
    private WorkstationFinancialValueDto SnapshotValue(
        FundAccountBrokerageSyncActivityDto projection, decimal? amount, string basis, string? currency = null,
        DateTimeOffset? observedAt = null)
    {
        // These readers reject incomplete lists and retain a null per omitted amount.
        // A missing buying-power field must not suppress an observed quantity or cash zero.
        var fieldEvidence = projection.Status.ComparisonAsOf.HasValue && ConsistentComparison(projection);
        if (amount is null || !fieldEvidence && (
            projection.AccountState is not { } state
            || !state.IsComplete || state.CompletenessIssues.Count != 0
            || state.FundAccountId != projection.FundAccountId
            || !string.Equals(state.ProviderId, projection.Link.ProviderId, StringComparison.OrdinalIgnoreCase)
            || state.ExternalAccountId != projection.Link.ExternalAccountId
            || state.ConnectionId != projection.Link.ConnectionId))
        {
            return WorkstationFinancialValueDto.FromDecimal(null, basis, currency,
                unavailableReason: "Complete brokerage snapshot unavailable");
        }

        // A recent sync can deliver a much older observation. Check both retained timestamps,
        // without substituting a portfolio retrieval time for the time of an individual mark.
        var now = _timeProvider.GetUtcNow();
        var retrievedAt = projection.AmountPassportSnapshot?.AsOf ?? projection.PortfolioRetrievedAt;
        var snapshot = retrievedAt.HasValue ? SnapshotAgeStatus(now - retrievedAt.Value) : null;
        var observation = observedAt.HasValue ? SnapshotAgeStatus(now - observedAt.Value) : null;
        if (snapshot == "blocked" || observation == "blocked")
            return WorkstationFinancialValueDto.FromDecimal(null, basis, currency,
                unavailableReason: "Brokerage observation is outside the allowed clock window");

        var stale = projection.Status.IsStale || snapshot == "stale" || observation == "stale";
        return new(amount.Value.ToString(CultureInfo.InvariantCulture), currency, basis, observedAt,
            stale ? WorkstationFinancialAvailability.Stale : WorkstationFinancialAvailability.Complete);
    }

    // A retained Robinhood position cannot distinguish omitted decimal fields from reported zeros.
    private static bool AmbiguousPositionZero(string providerId, decimal? value)
        => value == 0m && string.Equals(providerId, "robinhood", StringComparison.OrdinalIgnoreCase);

    private WorkstationFinancialValueDto PositionValue(FundAccountBrokerageSyncActivityDto projection,
        decimal? value, string basis, string? currency = null)
        => AmbiguousPositionZero(projection.Link.ProviderId, value)
            ? WorkstationFinancialValueDto.FromDecimal(null, basis, currency,
                unavailableReason: "Position field presence cannot be verified")
            : SnapshotValue(projection, value, basis, currency);

    // Alpaca permits an absent unrealized_pl even in a complete snapshot. The retained
    // decimal cannot tell that case apart from a reported zero.
    private static bool AmbiguousUnrealizedZero(string providerId, decimal? value)
        => value == 0m && string.Equals(providerId, "alpaca", StringComparison.OrdinalIgnoreCase);

    private WorkstationFinancialValueDto ValuationValue(FundAccountBrokerageSyncActivityDto projection,
        FundAccountBrokeragePositionDto position, decimal? amount, string basis)
    {
        if (position.ValuationBasis != nameof(BrokeragePositionValuationBasis.ProviderReported))
            return WorkstationFinancialValueDto.FromDecimal(null, basis, position.Currency,
                unavailableReason: "Provider valuation unavailable");
        if (basis == "UnrealizedPnl" && AmbiguousUnrealizedZero(projection.Link.ProviderId, amount))
            return WorkstationFinancialValueDto.FromDecimal(null, basis, position.Currency,
                unavailableReason: "Provider did not distinguish missing P&L from zero");

        // Account sync time does not identify the observation time of a position mark.
        return PositionValue(projection, amount, basis, position.Currency);
    }

    internal static IReadOnlyList<BrokerageHouseholdCurrencyTotalDto> BuildCurrencyTotals(IReadOnlyList<BrokerageHouseholdAccountDto> accounts)
        => accounts
            .Where(static account => account.Currency is not null && account.ComparisonAsOf is null)
            .GroupBy(static account => account.Currency!, StringComparer.Ordinal)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .Select(static group =>
            {
                var duplicate = group.Any(static account => account.HasDuplicateLink);
                if (duplicate || HasMixedEnvironments(group))
                {
                    var reason = duplicate ? DuplicateLinkWarning : "Brokerage balances from different environments cannot be combined.";
                    return new BrokerageHouseholdCurrencyTotalDto(group.Key, null, null, group.Count(),
                        CashValue: WorkstationFinancialValueDto.FromDecimal(null, "Cash", group.Key, unavailableReason: reason),
                        EquityValue: WorkstationFinancialValueDto.FromDecimal(null, "Equity", group.Key, unavailableReason: reason));
                }

                var cash = SumKnown(group.Select(static account => account.Cash));
                var equity = SumKnown(group.Select(static account => account.Equity));
                return new BrokerageHouseholdCurrencyTotalDto(group.Key, cash, equity, group.Count(),
                    CashValue: TotalValue(cash, group.Key, "Cash", group.Select(static a => a.CashValue)),
                    EquityValue: TotalValue(equity, group.Key, "Equity", group.Select(static a => a.EquityValue)));
            })
            .ToArray();

    private static WorkstationFinancialValueDto TotalValue(decimal? total, string currency, string basis,
        IEnumerable<WorkstationFinancialValueDto?> values)
    {
        var evidence = values.ToArray();
        var covered = evidence.Count(value => value is { ExactValue: not null } && value.Currency == currency);
        if (!total.HasValue || covered != evidence.Length)
            return new(null, currency, basis, null, WorkstationFinancialAvailability.Unavailable, covered, evidence.Length,
                "Complete account balances unavailable");

        var observedAt = evidence[0]!.ObservedAtUtc;
        var stale = evidence.Any(static value => value!.Availability == WorkstationFinancialAvailability.Stale);
        return new(total.Value.ToString(CultureInfo.InvariantCulture), currency, basis,
            evidence.All(value => value!.ObservedAtUtc == observedAt) ? observedAt : null,
            stale ? WorkstationFinancialAvailability.Stale : WorkstationFinancialAvailability.Complete, covered, evidence.Length);
    }

    private static decimal? SumKnown(IEnumerable<decimal?> values)
    {
        var total = 0m;
        foreach (var value in values)
        {
            if (value is not { } known)
                return null;
            total += known;
        }

        return total;
    }
}
