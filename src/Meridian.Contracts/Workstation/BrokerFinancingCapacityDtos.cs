using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>How recent a broker's account observation is against the sync's own staleness limit.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrokerObservationFreshnessDto>))]
public enum BrokerObservationFreshnessDto
{
    /// <summary>No account report is retained for the account's current link.</summary>
    NotReported = 0,
    Current = 1,
    /// <summary>
    /// The report is older than the limit, or dated further in the future than a clock difference
    /// explains. Its figures are the last known, not the present.
    /// </summary>
    Stale = 2
}

/// <summary>Where a maintenance headroom figure came from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrokerHeadroomBasisDto>))]
public enum BrokerHeadroomBasisDto
{
    /// <summary>Neither an excess-liquidity figure nor both equity and maintenance margin were reported.</summary>
    NotAvailable = 0,
    /// <summary>
    /// The excess-liquidity figure the account sync supplied. A broker may report it directly; an
    /// adapter may also calculate it from the broker's equity and maintenance figures.
    /// </summary>
    ExcessLiquidityFromSync = 1,
    /// <summary>Calculated here as reported equity less reported maintenance margin.</summary>
    EquityLessMaintenanceMargin = 2
}

/// <summary>
/// What one linked broker account last reported about its borrowing and its margin room.
/// </summary>
/// <remarks>
/// Every amount is in <see cref="Currency"/> and is the broker's observation at
/// <see cref="ReportedAt"/>. Null means the broker did not report it, which is never zero.
/// Buying power is capacity to buy on margin: it is not cash, not a debt and not an authorization
/// to borrow.
/// </remarks>
/// <param name="Borrowed">The broker margin debit. Zero only when the broker's figures show no loan.</param>
/// <param name="MaintenanceHeadroom">
/// Equity above the maintenance requirement; negative when the account is below it.
/// <see cref="HeadroomBasis"/> says whether the account sync supplied it or it was calculated here.
/// </param>
/// <param name="HeadroomShareOfEquity">Headroom divided by equity, when equity is positive.</param>
/// <param name="BorrowedShareOfEquity">Borrowed divided by equity, when equity is positive.</param>
/// <param name="CountedInTotals">
/// False when the same broker account is linked more than once and another row stands for it. That
/// row is in the currency totals when it has a report with a currency.
/// </param>
public sealed record BrokerFinancingAccountDto(
    Guid FundAccountId,
    string ProviderId,
    string ExternalAccountId,
    string? ConnectionId,
    string Environment,
    DateTimeOffset? ReportedAt,
    BrokerObservationFreshnessDto Freshness,
    string? Currency,
    string? MarginRegime,
    decimal? Borrowed,
    decimal? Equity,
    decimal? Cash,
    decimal? SettledCash,
    decimal? UnsettledCash,
    decimal? InitialMargin,
    decimal? MaintenanceMargin,
    decimal? MaintenanceHeadroom,
    BrokerHeadroomBasisDto HeadroomBasis,
    decimal? HeadroomShareOfEquity,
    decimal? BorrowedShareOfEquity,
    decimal? BuyingPower,
    decimal? RegTBuyingPower,
    decimal? SpecialMemorandumAccount,
    bool IsComplete,
    bool CountedInTotals,
    IReadOnlyList<string> Notes);

/// <summary>
/// Broker-reported borrowing and margin room for the accounts of one environment that report in one
/// currency. Nothing is converted, and paper and live accounts are never added together.
/// </summary>
/// <remarks>
/// A sum is null when no counted account reported the figure, and the matching
/// <c>AccountsWithout…</c> count says how many did not. Headroom is not summed: room at one broker
/// cannot meet a requirement at another without a transfer.
/// </remarks>
public sealed record BrokerFinancingCurrencyDto(
    string Environment,
    string Currency,
    int AccountCount,
    int StaleAccountCount,
    decimal? Borrowed,
    int AccountsWithoutBorrowed,
    decimal? Equity,
    int AccountsWithoutEquity,
    decimal? SettledCash,
    int AccountsWithoutSettledCash,
    decimal? SmallestMaintenanceHeadroom,
    int AccountsWithoutHeadroom,
    int AccountsBelowMaintenance,
    DateTimeOffset? OldestObservationAt,
    DateTimeOffset? LatestObservationAt);

/// <summary>
/// Borrowing and margin room across every linked broker account the caller may see, read from
/// retained sync views. No broker is contacted; nothing here is a ledger balance or an approval.
/// </summary>
/// <param name="StaleAfterMinutes">The age beyond which an observation is marked stale.</param>
/// <param name="AccountsNotReported">Accounts with no retained report or no reported currency. They are in no total.</param>
public sealed record BrokerFinancingCapacityDto(
    DateTimeOffset GeneratedAt,
    int StaleAfterMinutes,
    IReadOnlyList<BrokerFinancingCurrencyDto> Currencies,
    IReadOnlyList<BrokerFinancingAccountDto> Accounts,
    int AccountsNotReported,
    IReadOnlyList<string> Notes);
