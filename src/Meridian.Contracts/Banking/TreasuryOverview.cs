namespace Meridian.Contracts.Banking;

/// <summary>Exact amounts are decimal strings. Missing amounts never mean zero.</summary>
public sealed record TreasuryCashRead(Guid SnapshotId, string? Cash, string? PendingSettlement, string? Currency,
    DateOnly AsOf, DateTimeOffset RecordedAt, string Source, DateTimeOffset? ProviderBalanceAt, DateTimeOffset? FetchedAt,
    string? SelectedLessRead = null);

public sealed record TreasuryCashTrace(Guid AccountId, Guid SelectedSnapshotId, IReadOnlyList<TreasuryCashRead> Reads);

public sealed record TreasuryHolding(string HoldingId, Guid LinkId, string Symbol, string? Currency, string Quantity,
    DateTimeOffset ReadAt, string Pledged, string? Unpledged, string? Warning);

public sealed record TreasuryAccountReview(Guid AccountId, string Name, string AccountCode, string? InstitutionHint,
    string SubjectVersion, string BaseCurrency, TreasuryCashRead? Balance, string? CashExcluded,
    string? Broker, string? Environment, string? Margin, string? MarginCurrency,
    DateTimeOffset? ReportedAt, string? MarginExcluded, IReadOnlyList<TreasuryHolding> Holdings, string? HoldingsNote)
{
    public bool IsBank { get; init; }
    public bool SupportsPhysicalProfile { get; init; }
}

public sealed record TreasuryFacilityReview(Guid FacilityId, string SubjectVersion);

public sealed record TreasuryInstitutionTotal(Guid InstitutionId, string LegalName, string Measure, string Currency,
    string? KnownAmount, int Observations, int Unknown, DateOnly? FirstAsOf, DateOnly? LastAsOf);

public sealed record TreasuryCalendarDate(string EntryId, DateOnly Due, string Event, string Subject,
    string? ConfirmedInstitution, string? SignedAmount, string? Currency, string? Reference);

public sealed record TreasuryOverviewDto(
    string FundProfileId, DateTimeOffset GeneratedAt, ExternalLiabilityListDto Liabilities,
    IReadOnlyList<ExternalLiabilityCurrencyTotalDto> OutsideTotals, TreasuryRegister Register,
    IReadOnlyList<TreasuryAccountReview> Accounts, IReadOnlyList<TreasuryFacilityReview> Facilities,
    IReadOnlyList<TreasuryInstitutionTotal> ByInstitution, IReadOnlyList<TreasuryCalendarDate> Calendar,
    IReadOnlyList<string> Notes);

public sealed record TreasuryLedgerLine(Guid PeriodId, Guid JournalId, Guid LineId, DateOnly EffectiveDate,
    string Debit, string Credit);

public sealed record TreasuryLedgerComparison(Guid ObservationId, Guid LedgerBookId, string AccountName,
    string? FinancialAccountId, string AccountingBasis, string Currency, DateOnly AsOf, string? Principal,
    string? PostedLiability, string? Difference, IReadOnlyList<TreasuryLedgerLine> Lines);
