namespace Meridian.Contracts.Workstation;

/// <summary>
/// Ledger NAV on one economic date, from every journal recorded by now against only those recorded by
/// an earlier day. Neither figure is the NAV that was reported or approved on that day.
/// </summary>
/// <param name="FundProfileId">The fund profile.</param>
/// <param name="NavDate">The economic date both sides value.</param>
/// <param name="KnownOn">The recorded-by day, to the end of that day in UTC.</param>
/// <param name="Comparison">Current is recorded by now; Baseline is recorded by <paramref name="KnownOn"/>. Both end on <paramref name="NavDate"/>.</param>
/// <param name="LateJournalCount">
/// Journals dated on or before <paramref name="NavDate"/> and recorded after <paramref name="KnownOn"/>;
/// null when recording times or a single ledger currency could not be established, or another currency was requested.
/// </param>
/// <param name="LateJournals">The most recently recorded of those journals, newest first; empty when withheld.</param>
/// <param name="LateJournalsWithheld">True when the caller may see the count but not the journals.</param>
public sealed record FundNavKnownOnDto(
    string FundProfileId,
    DateOnly NavDate,
    DateOnly KnownOn,
    PeriodComparisonDto Comparison,
    int? LateJournalCount,
    IReadOnlyList<FundNavLateJournalDto> LateJournals,
    bool LateJournalsWithheld);

/// <summary>One journal recorded after the known-on day.</summary>
/// <param name="JournalEntryId">The journal.</param>
/// <param name="PeriodId">Its accounting period.</param>
/// <param name="AccountingTimestamp">When the journal takes effect.</param>
/// <param name="RecordedAt">When Meridian recorded it.</param>
/// <param name="Description">The journal's description.</param>
/// <param name="TotalDebits">Total debits in the ledger book's currency. This is not the journal's effect on NAV.</param>
public sealed record FundNavLateJournalDto(
    Guid JournalEntryId,
    Guid PeriodId,
    DateTimeOffset AccountingTimestamp,
    DateTimeOffset RecordedAt,
    string Description,
    decimal TotalDebits);
