using System.Text.Json.Serialization;
using Meridian.Contracts.Accounting.Lots;

namespace Meridian.Contracts.Ledger;

[JsonConverter(typeof(JsonStringEnumConverter<LedgerStatementTradesStatus>))]
public enum LedgerStatementTradesStatus
{
    /// <summary>At least one trade can post.</summary>
    Ready,

    /// <summary>Nothing can post until the listed reasons are resolved.</summary>
    Blocked,

    /// <summary>Every trade of the period has its place in the books.</summary>
    Complete
}

[JsonConverter(typeof(JsonStringEnumConverter<LedgerStatementTradeStatus>))]
public enum LedgerStatementTradeStatus
{
    Ready,
    Blocked,
    Posted,

    /// <summary>Already posted from a broker order, so it is not posted again.</summary>
    MatchedToOrder,
    Excluded
}

[JsonConverter(typeof(JsonStringEnumConverter<LedgerStatementTradeSide>))]
public enum LedgerStatementTradeSide
{
    Buy,
    Sell
}

/// <summary>
/// The purchases and sales that accepted statements show for one account and period of a ledger book,
/// and the entries that would post. Amounts and quantities are plain decimal text.
/// </summary>
/// <param name="Accounts">Accounts that belong to the owner of the book.</param>
/// <param name="Periods">Accounting periods after the account's opening, oldest first. Empty until an opened account is chosen.</param>
/// <param name="CanPost">Whether this caller may post. Set by the host after authorization.</param>
public sealed record LedgerStatementTradesDto(
    Guid LedgerBookId,
    string BookName,
    string Currency,
    IReadOnlyList<LedgerAccountOpeningAccountDto> Accounts,
    Guid? AccountId,
    IReadOnlyList<LedgerStatementTradesPeriodDto> Periods,
    Guid? PeriodId,
    LedgerStatementTradesReviewDto? Review,
    bool CanPost = false);

public sealed record LedgerStatementTradesPeriodDto(Guid PeriodId, string Label, DateOnly StartDate, DateOnly EndDate, bool Open);

/// <param name="SaleMethod">How sales choose the lots they sell.</param>
/// <param name="SaleMethodFixed">True once the account has a method in the books; it can no longer be chosen here.</param>
/// <param name="Blockers">Why nothing in the period can post. Reasons for one trade are on that trade.</param>
/// <param name="Attestation">Who prepared and who posts, in words that stay with the journals.</param>
/// <param name="ReviewToken">Identifies exactly what was reviewed; present only when something can post.</param>
public sealed record LedgerStatementTradesReviewDto(
    LedgerStatementTradesStatus Status,
    OpenLotReliefMethod SaleMethod,
    bool SaleMethodFixed,
    IReadOnlyList<LedgerStatementTradeDto> Trades,
    IReadOnlyList<string> Blockers,
    IReadOnlyList<string> Notes,
    bool SelfAttested,
    string Attestation,
    string? ReviewToken);

/// <param name="NetCash">Cash paid or received, fees included.</param>
/// <param name="Cost">Cost added by a purchase or taken out by a sale.</param>
/// <param name="Gain">Gain of a sale after fees; negative for a loss.</param>
/// <param name="Lots">The lots a sale takes, oldest choice first. Empty for a purchase.</param>
/// <param name="Reason">Why the trade is blocked, or how it was matched or excluded.</param>
public sealed record LedgerStatementTradeDto(
    string TradeId,
    DateOnly TradeDate,
    DateOnly? SettlementDate,
    LedgerStatementTradeStatus Status,
    LedgerStatementTradeSide Side,
    string Symbol,
    string Quantity,
    string? Price,
    string? Fees,
    string? NetCash,
    string? Cost,
    string? Gain,
    IReadOnlyList<LedgerStatementTradeLotDto> Lots,
    string? Reason);

public sealed record LedgerStatementTradeLotDto(string LotId, DateOnly AcquiredDate, string Quantity, string Cost);

/// <summary>Posts exactly the trades the operator reviewed as ready.</summary>
public sealed record PostLedgerStatementTradesRequest(
    Guid AccountId, Guid PeriodId, OpenLotReliefMethod SaleMethod, string ReviewToken);
