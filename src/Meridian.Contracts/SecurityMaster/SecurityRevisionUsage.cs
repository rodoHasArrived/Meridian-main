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
}

/// <summary>
/// Records known to have used one Security Master revision. <see cref="Items"/> is what could be read;
/// <see cref="Untraced"/> names what could not, so an empty list never means "nothing used it".
/// </summary>
/// <param name="Version">The security's event-stream version.</param>
/// <param name="Truncated">True when at least one source held more rows than the response limit.</param>
public sealed record SecurityRevisionUsageDto(
    Guid SecurityId,
    long Version,
    IReadOnlyList<SecurityRevisionUsageItemDto> Items,
    IReadOnlyList<SecurityRevisionUsageGapDto> Untraced,
    bool Truncated);

/// <summary>One retained record that recorded the revision as its input.</summary>
/// <param name="Kind">A <see cref="SecurityRevisionUsageKinds"/> value.</param>
/// <param name="Id">The record's own identifier.</param>
/// <param name="AsOf">The record's own effective or recording time.</param>
/// <param name="JournalEntryId">The posted journal, when the record led to one.</param>
/// <param name="Route">A read-only API route for the record, when one exists. It is not a workstation screen.</param>
public sealed record SecurityRevisionUsageItemDto(
    string Kind,
    string Id,
    string Label,
    DateTimeOffset? AsOf,
    string? Status,
    Guid? JournalEntryId,
    string? Route);

/// <summary>A kind of record that may have used the revision but could not be fully checked, and why.</summary>
public sealed record SecurityRevisionUsageGapDto(string Kind, string Reason);
