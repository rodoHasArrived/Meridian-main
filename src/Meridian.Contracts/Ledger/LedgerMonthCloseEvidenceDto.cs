namespace Meridian.Contracts.Ledger;

/// <summary>A page from a verified hard-close snapshot. Other periods can include overlapping adjustments.</summary>
public sealed record LedgerMonthCloseEvidenceDto(
    Guid LedgerBookId,
    Guid PeriodId,
    string PeriodVersion,
    DateOnly StartDate,
    DateOnly EndDate,
    Guid CloseEventId,
    DateTimeOffset ClosedAt,
    string ClosedBy,
    string ContentHashSha256,
    int PeriodCount,
    int HistoryCount,
    bool History,
    Guid? ReferenceId,
    int MatchingCount,
    int Offset,
    int PageSize,
    IReadOnlyList<LockedJournalDto> Journals);

/// <summary>The journal as retained at close, independent of later corrections to the live ledger.</summary>
public sealed record LockedJournalDto(
    Guid JournalEntryId,
    Guid PeriodId,
    DateOnly AccountingDate,
    DateTimeOffset RecordedAt,
    string Description,
    string AccountingBasis,
    string AccountingPolicyId,
    string AccountingPolicyVersion,
    string PostingKind,
    Guid? SecurityId,
    Guid? SourceEventId,
    Guid? SourceJournalEntryId,
    IReadOnlyList<LockedJournalLineDto> Lines);

/// <summary>Functional debit and credit amounts are exact decimal strings. Legacy lines can lack currency evidence.</summary>
public sealed record LockedJournalLineDto(
    Guid EntryId,
    string Account,
    string AccountType,
    string? FinancialAccountId,
    Guid? SecurityId,
    Guid? InstrumentId,
    string? Symbol,
    string Debit,
    string Credit,
    LockedJournalCurrencyDto? Currency);

public sealed record LockedJournalCurrencyDto(
    string FunctionalCurrency,
    string TransactionCurrency,
    string TransactionDebit,
    string TransactionCredit,
    string FxRateToFunctional);
