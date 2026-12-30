using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

[JsonConverter(typeof(JsonStringEnumConverter<BrokerageValueBridgeLineKind>))]
public enum BrokerageValueBridgeLineKind
{
    DepositsLessWithdrawals = 0,
    DividendsAndInterest = 1,
    FeesAndInterestCharged = 2,
    OtherCash = 3,
    /// <summary>What the recorded cash does not explain. It is a remainder, not a measured price change.</summary>
    Remainder = 4,
    /// <summary>Listed only when the broker recorded one. It is not dividend income.</summary>
    CapitalGainDistributions = 5,
    /// <summary>Listed only when the broker recorded one. It is the holder's own capital, not income.</summary>
    ReturnOfCapital = 6,
    /// <summary>Listed only when the broker recorded some. It is tax, not income or a fee.</summary>
    WithholdingTax = 7
}

/// <summary>
/// One recorded row behind a bridge line. The amount is signed and exact. It is null for a trade fill
/// the broker sent without a cash amount; the description then gives its quantity and price.
/// </summary>
[JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
public sealed record BrokerageValueBridgeEntryDto(
    string TransactionId,
    string TransactionType,
    string Category,
    decimal? Amount,
    DateTimeOffset PostedAt,
    string? Symbol,
    string? Description);

/// <summary>
/// One signed step from the opening to the closing value. On the remainder line the entries are the
/// recorded purchases, sales and mergers for cash: they exchange cash for holdings, so they are listed and not added.
/// </summary>
[JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
public sealed record BrokerageValueBridgeLineDto(
    BrokerageValueBridgeLineKind Kind,
    string Label,
    decimal Amount,
    IReadOnlyList<BrokerageValueBridgeEntryDto> Entries);

/// <summary>
/// Why a broker account's value changed between two recorded balance dates, in one currency.
/// Opening value plus every line equals closing value exactly. When any input is missing,
/// <see cref="IsAvailable"/> is false, no amount is given and <see cref="Reasons"/> says why.
/// </summary>
[JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
public sealed record BrokerageValueBridgeDto(
    Guid FundAccountId,
    string? ProviderId,
    string? ExternalAccountId,
    DateOnly? From,
    DateOnly? To,
    bool IsAvailable,
    DateOnly? OpeningDate,
    DateOnly? ClosingDate,
    string? Currency,
    decimal? OpeningValue,
    decimal? ClosingValue,
    IReadOnlyList<BrokerageValueBridgeLineDto> Lines,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<string> Notes,
    IReadOnlyList<DateOnly> NearestOpeningDates,
    IReadOnlyList<DateOnly> NearestClosingDates,
    DateTimeOffset? SyncedAt)
{
    public Guid? LinkId { get; init; }
    public BrokerageActivityCoverageReportDto? Coverage { get; init; }
}
