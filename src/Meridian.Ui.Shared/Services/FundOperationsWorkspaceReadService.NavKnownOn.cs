using System.Globalization;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

public sealed partial class FundOperationsWorkspaceReadService
{
    /// <summary>The most journals a known-on response lists; the full count is always given.</summary>
    internal const int MaxLateJournals = 100;

    /// <summary>
    /// Ledger NAV on <paramref name="navDate"/> from every journal recorded by now, against the same
    /// date from only the journals recorded by the end of <paramref name="knownOn"/> (UTC). The journals
    /// are read once, so the difference is exactly the effect of those recorded after that day. It needs
    /// a journal store that stamps recording times. <paramref name="includeJournals"/> is false for a
    /// caller without ledger read access, who gets the count only. NAV is a sum in the ledger books' own
    /// currency, so <paramref name="currency"/> can only confirm that currency, never relabel the figures.
    /// </summary>
    public async Task<FundNavKnownOnDto> GetNavKnownOnAsync(
        string fundProfileId,
        DateOnly navDate,
        DateOnly knownOn,
        string? currency,
        bool includeJournals,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fundProfileId);
        ct.ThrowIfCancellationRequested();

        var fund = fundProfileId.Trim();
        var generatedAt = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(generatedAt.UtcDateTime);
        var asOf = EndOfUtcDay(navDate);
        var cutoff = EndOfUtcDay(knownOn);
        var runs = await LoadRunsAsync(CaptureContext(fund, asOf), ct).ConfigureAwait(false);
        var subject = ResolveDisplayName(fund, runs);
        string? ledgerCurrency = null; // Unknown until the books are read.
        // Both sides value the same day, so an unfinished day is unfinished on both.
        var current = PointInTimeWindow(asOf, isPartial: navDate == today);
        var baseline = current;

        FundNavKnownOnDto Result(
            string status,
            string? reason,
            IReadOnlyList<PeriodComparisonLineDto> lines,
            IReadOnlyList<string> notes,
            IReadOnlyList<LedgerJournalEntryRecord>? late = null) =>
            new(fund, navDate, knownOn,
                new PeriodComparisonDto(status, reason, subject, ledgerCurrency, current, baseline, lines, notes, generatedAt)
                { Basis = _ledgerJournalStore is null ? null : NavLedgerBasis },
                late?.Count,
                includeJournals && late is not null ? late.Take(MaxLateJournals).Select(ToLateJournal).ToArray() : [],
                LateJournalsWithheld: !includeJournals && late is { Count: > 0 });

        if (navDate > today || knownOn > today)
        {
            return Result(PeriodComparisonStatus.Incompatible, "Both dates must be today or earlier (UTC).", [], []);
        }

        if (_ledgerJournalStore is null)
        {
            return Result(PeriodComparisonStatus.Unavailable,
                "This needs the posted ledger. Strategy-run journals do not keep the time they were recorded.", [], []);
        }

        if (!_ledgerJournalStore.StampsRecordingTime)
        {
            return Result(PeriodComparisonStatus.Unavailable,
                "This ledger store does not keep a reliable time for when each journal was recorded.", [], [NavLedgerSourceNote]);
        }

        if (!_ledgerJournalStore.ProvesCommitVisibility)
        {
            return Result(PeriodComparisonStatus.Unavailable,
                "Historical NAV is unavailable because this ledger cannot verify which journals had committed by the cutoff.", [], [NavLedgerSourceNote]);
        }

        var notes = new List<string>
        {
            NavLedgerSourceNote,
            "Uses when Meridian recorded each journal. Imported history counts from the day it was imported.",
            "Asset classes use today's Security Master, so a reclassified security shows its current class on both sides.",
            "This is not the NAV that was reported or approved on that date."
        };
        if (knownOn < navDate)
        {
            notes.Add($"{Day(knownOn)} is before the NAV date, so later activity in the period had not happened yet.");
        }

        var (books, records) = await _ledgerJournalStore
            .LoadFundJournalsAsOfAsync(fund, asOf, AccountingBasisKindDto.Primary, ct)
            .ConfigureAwait(false);
        if (records.Any(static record => record.CreatedAt == default))
        {
            return Result(PeriodComparisonStatus.Unavailable,
                "At least one journal has no recording time, so what was recorded by that day cannot be established.", [], notes);
        }

        if (records.Count == 0)
        {
            return Result(PeriodComparisonStatus.Unavailable, $"The posted ledger has no journals dated on or before {Day(navDate)}.", [], notes);
        }

        var currencies = books
            .Select(static book => string.IsNullOrWhiteSpace(book.BaseCurrency) ? null : book.BaseCurrency.Trim().ToUpperInvariant())
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (books.Count > 1 && currencies.Contains(null))
        {
            return Result(PeriodComparisonStatus.Unavailable,
                "At least one of this fund's ledger books does not state its currency, so the books cannot be added together.", [], notes);
        }

        if (currencies.Length > 1)
        {
            return Result(PeriodComparisonStatus.Unavailable,
                $"This fund's ledger books use different currencies ({string.Join(", ", currencies)}). They are not converted, so they cannot be added together.", [], notes);
        }

        ledgerCurrency = currencies.Single();
        if (!string.IsNullOrWhiteSpace(currency) && !string.Equals(currency.Trim(), ledgerCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return Result(PeriodComparisonStatus.Unavailable,
                ledgerCurrency is null
                    ? "The ledger book does not state its currency, so the requested currency cannot be confirmed."
                    : $"The ledger is kept in {ledgerCurrency}, not the requested currency. Figures are not converted.", [], notes);
        }

        var late = records
            .Where(record => record.CreatedAt > cutoff)
            .OrderByDescending(static record => record.CreatedAt)
            .ThenByDescending(static record => record.GlobalSequence)
            .ToArray();
        if (late.Length == records.Count)
        {
            return Result(PeriodComparisonStatus.Unavailable,
                $"No journals dated on or before the NAV date had been recorded by {Day(knownOn)}.", [], notes, late);
        }

        // One read serves both sides, so a journal recorded meanwhile cannot appear as a difference.
        var currentNav = await NavRecordedByAsync(DateTimeOffset.MaxValue).ConfigureAwait(false);
        var baselineNav = await NavRecordedByAsync(cutoff).ConfigureAwait(false);
        if (currentNav.ComponentCount == 0 || baselineNav.ComponentCount == 0)
        {
            var side = currentNav.ComponentCount == 0 ? "by now" : $"by {Day(knownOn)}";
            return Result(PeriodComparisonStatus.Unavailable, $"The journals recorded {side} have no NAV components.", [], notes, late);
        }

        return Result(PeriodComparisonStatus.Ready, null, NavComparisonLines(currentNav, baselineNav), notes, late);

        Task<FundNavAttributionSummaryDto> NavRecordedByAsync(DateTimeOffset recordedBy) =>
            BuildNavSummaryAsync(fund, ledgerCurrency ?? string.Empty,
                PostToFundBook(fund, LedgerJournalStoreHydrationExtensions.HydrateRecordedBy(records, recordedBy)), asOf, ct);
    }

    private static DateTimeOffset EndOfUtcDay(DateOnly day) => new(day.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);

    private static string Day(DateOnly day) => day.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);

    private static FundNavLateJournalDto ToLateJournal(LedgerJournalEntryRecord record) => new(
        record.Entry.JournalEntryId,
        record.PeriodId,
        record.Entry.Timestamp,
        record.CreatedAt,
        record.Entry.Description,
        record.Entry.Lines.Sum(static line => line.Debit));
}
