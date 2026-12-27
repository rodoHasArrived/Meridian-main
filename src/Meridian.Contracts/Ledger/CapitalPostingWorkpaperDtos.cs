namespace Meridian.Contracts.Ledger;

/// <summary>Current manual subscription and redemption evidence in one legal entity's ledger book.</summary>
public sealed record CapitalPostingWorkpaperDto(
    string FundProfileId,
    Guid LedgerBookId,
    IReadOnlyList<CapitalPostingWorkpaperRowDto> Rows,
    IReadOnlyList<CapitalPostingCurrencyTotalDto> CurrencyTotals)
{
    public bool IsComplete => Rows.All(row => row.Issue is null);
}

/// <summary>Activity is the signed draft amount. Ledger amount is the observed credit less debit on investor equity.</summary>
public sealed record CapitalPostingWorkpaperRowDto(
    Guid? DraftId,
    Guid? JournalEntryId,
    string? PeriodId,
    string? FundEventId,
    string? CapitalAccountId,
    string? InvestorId,
    string Status,
    string? Currency,
    decimal? ActivityAmount,
    decimal? LedgerAmount,
    string? Issue);

/// <summary>Totals cover evidenced rows. Consult IsComplete and row issues before relying on the tie-out.</summary>
public sealed record CapitalPostingCurrencyTotalDto(
    string Currency,
    decimal PendingActivity,
    decimal PostedActivity,
    decimal PostedLedgerAmount)
{
    public decimal Difference => PostedLedgerAmount - PostedActivity;
}
