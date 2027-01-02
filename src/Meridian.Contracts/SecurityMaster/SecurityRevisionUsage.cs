using System.Text.Json.Serialization;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>Kinds of retained record that <see cref="SecurityRevisionUsageDto"/> can list or name as untraced.</summary>
public static class SecurityRevisionUsageKinds
{
    public const string AccountingEventProjection = "accounting-event-projection";
    public const string JournalEntry = "journal-entry";
    public const string CertifiedReport = "certified-report";
    public const string CashFlowReceipt = "cash-flow-receipt";
    public const string BacktestRun = "backtest-run";
    public const string StrategyEvidence = "strategy-evidence";
    public const string TaxLot = "tax-lot";
    public const string JournalLeg = "journal-leg";
    public const string PriceReceipt = "price-receipt";
    public const string PositionValuation = "position-valuation";
}

/// <summary>
/// Records traceable to one Security Master revision. An empty list cannot establish that no one used it.
/// </summary>
/// <param name="SecurityId">The canonical instrument whose revision was queried.</param>
/// <param name="Version">The security's event-stream version.</param>
/// <param name="Items">Accessible records with a retained link to this revision.</param>
/// <param name="Untraced">Coverage gaps, including sources that cannot establish ownership or version.</param>
/// <param name="Truncated">True when at least one source held more rows than the response limit.</param>
public sealed record SecurityRevisionUsageDto(
    Guid SecurityId,
    long Version,
    IReadOnlyList<SecurityRevisionUsageItemDto> Items,
    IReadOnlyList<SecurityRevisionUsageGapDto> Untraced,
    bool Truncated);

/// <summary>A retained record with a direct revision pin or a verified link through a pinned calculation or posting.</summary>
/// <param name="Kind">A <see cref="SecurityRevisionUsageKinds"/> value.</param>
/// <param name="Id">The record's own identifier.</param>
/// <param name="Label">A display description of the record or the action that used it.</param>
/// <param name="AsOf">The record's own effective or recording time.</param>
/// <param name="Status">The source record's state, when available.</param>
/// <param name="JournalEntryId">The posted journal, when the record led to one.</param>
public sealed record SecurityRevisionUsageItemDto(
    string Kind,
    string Id,
    string Label,
    DateTimeOffset? AsOf,
    string? Status,
    Guid? JournalEntryId)
{
    /// <summary>The authorized ledger book of a retained calculation or posting.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? LedgerBookId { get; init; }

    /// <summary>The exact selection used by this valuation. Several valuations can share a receipt.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PriceReceiptId { get; init; }

    /// <summary>The immutable posting that changed this lot or produced this journal line.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? MutationBatchId { get; init; }

    /// <summary>The accounting period of the retained posting.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PeriodId { get; init; }
}

/// <summary>A kind of record that may have used the revision but could not be fully checked, and why.</summary>
public sealed record SecurityRevisionUsageGapDto(string Kind, string Reason);
