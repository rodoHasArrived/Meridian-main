namespace Meridian.Contracts.Ledger;

/// <summary>One ledger book's scheduled management fees, performance fees and fund expenses, and the runs so far.</summary>
/// <param name="SchedulingIssue">Why schedules and runs cannot be read, when they cannot.</param>
/// <param name="CanSetUpScheduling">The caller may provision recurring journals on a host that never had them.</param>
public sealed record FundFeeWorkbenchDto(
    string FundProfileId,
    Guid LedgerBookId,
    string Currency,
    bool CanManage,
    bool CanSetUpScheduling,
    string? SchedulingIssue,
    IReadOnlyList<FundFeeScheduleDto> Schedules,
    IReadOnlyList<FundFeeRunDto> Runs);

/// <summary>The terms a schedule was retained with. Rates are percentages; only the terms its kind uses are present.</summary>
/// <param name="HighWaterMarkDate">The close the high-water mark was measured at. Null on a performance fee means the schedule never stated it, so its runs are blocked.</param>
/// <param name="OpeningBalanceDate">The day the book's opening balance is posted, when the mark was measured before the books start.</param>
public sealed record FundFeeTermsDto(
    decimal? RatePercent,
    decimal? YearBasisDays,
    decimal? HighWaterMark,
    DateOnly? HighWaterMarkDate,
    DateOnly? OpeningBalanceDate,
    decimal? HurdleAmount,
    bool Crystallize,
    decimal? AnnualAmount,
    string? ExpenseId);

/// <param name="Kind">The posting calculation: management-fee-accrual, performance-fee-accrual or fund-expense-accrual.</param>
/// <param name="MonthEnd">Runs fall on month ends. False only for schedules created through the general recurring-journal API.</param>
/// <param name="LastRunOn">The last date it may run, or null while it continues. Before <paramref name="FirstRunOn"/> when it was ended before any run.</param>
/// <param name="AccrueFrom">The stated first accrual day; null means the start of the period covering the first run.</param>
public sealed record FundFeeScheduleDto(
    string ScheduleId,
    int Version,
    string Kind,
    string EntityId,
    string Cadence,
    bool MonthEnd,
    DateOnly FirstRunOn,
    DateOnly? LastRunOn,
    DateOnly? AccrueFrom,
    FundFeeTermsDto Terms,
    string CreatedBy,
    DateTimeOffset CreatedAtUtc,
    string? EndedBy,
    DateTimeOffset? EndedAtUtc,
    string? EndReason);

/// <param name="State">The retained occurrence state: Claimed, Drafted, Blocked, DefinitionChanged or NoDraftRequired.</param>
/// <param name="Reduces">The journal takes back part of a fee accrued earlier.</param>
/// <param name="Basis">How the amount was calculated, as retained in the journal's memo.</param>
public sealed record FundFeeRunDto(
    string OccurrenceId,
    string ScheduleId,
    string Kind,
    string? ExpenseId,
    DateOnly EffectiveDate,
    string State,
    decimal? Amount,
    bool Reduces,
    string? Basis,
    Guid? JournalEntryId,
    string? JournalStatus,
    string? PeriodId,
    string? Reason,
    string? LockOwner,
    string? ReopenPath);

public sealed record FundFeePreviewDto(string Fingerprint, string Currency, IReadOnlyList<string> Warnings, IReadOnlyList<FundFeePreviewRunDto> Runs);

/// <param name="Amount">What the run would draft, or null when that cannot be known yet.</param>
/// <param name="Certainty">Exact, Estimate (from the ledger as it stands now) or AfterPreviousRun.</param>
/// <param name="Blocker">Why this run would not draft, or null.</param>
/// <param name="PeriodMissing">No accounting period covers the date yet. A later run can still become possible.</param>
public sealed record FundFeePreviewRunDto(
    DateOnly EffectiveDate,
    DateOnly? WindowStart,
    decimal? Amount,
    bool Reduces,
    string Certainty,
    string? Basis,
    string? Blocker,
    bool PeriodMissing);
