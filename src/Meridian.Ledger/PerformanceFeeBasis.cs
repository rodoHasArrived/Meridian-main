using System.Globalization;
using Meridian.Contracts.Ledger;

namespace Meridian.Ledger;

/// <summary>
/// The high-water mark a performance fee is measured against: its level and the close at which it
/// was set. <see cref="JournalEntryId"/> names the crystallization journal that set it, or is null
/// when the mark comes from the schedule terms or from a crystallization that needed no journal.
/// </summary>
public sealed record PerformanceFeeMark(decimal HighWaterMark, DateOnly MarkDate, Guid? JournalEntryId)
{
    /// <summary>
    /// The day the ledger's opening balance is posted, stated when the mark was measured before the
    /// books start. Net assets are then read at the close of this day; the hurdle still runs from the mark date.
    /// </summary>
    public DateOnly? OpeningBalanceDate { get; init; }

    /// <summary>The close the ledger is first read at.</summary>
    public DateOnly ReadFrom => OpeningBalanceDate ?? MarkDate;
}

/// <summary>
/// The fee a crystallizing run found already booked, so that it needed no journal: the cumulative fee and the close it
/// was measured from. Retained with the run, because only this tells later that a correction changed what it settled.
/// </summary>
/// <param name="MeasuredFromTerms">Whether that close is the one the schedule stated; otherwise an earlier crystallization set it.</param>
public sealed record SettledPerformanceFee(decimal CumulativeFee, DateOnly MeasuredFrom, bool MeasuredFromTerms);

/// <summary>A crystallizing run that needed no journal. <paramref name="Fee"/> is null for a run completed before the fee was retained.</summary>
public sealed record SettledCrystallization(DateOnly Date, SettledPerformanceFee? Fee = null);

/// <summary>
/// What a performance fee is measured on between the close of the mark date and the close of
/// <see cref="AsOf"/>.
/// </summary>
/// <param name="NetAssetsAtMark">Ledger net assets at the close of the mark date, or of the stated opening balance date.</param>
/// <param name="NetAssetsAsOf">Ledger net assets at the close of the measurement date.</param>
/// <param name="PerformanceSinceMark">Net income since the mark, before any performance fee.</param>
/// <param name="FeeAccruedSinceMark">Performance fee expense booked since the mark.</param>
/// <param name="CapitalMovementSinceMark">
/// Change in net assets that is not income: subscriptions, redemptions and distributions. It is
/// left out of the fee, so contributed capital never earns a fee and a redemption never reduces one.
/// </param>
/// <param name="NavBeforeFee">Net assets at the mark plus performance since: the flow-adjusted value compared with the mark.</param>
/// <param name="Hurdle">Fixed hurdle amount plus the rate hurdle accrued on the mark since the mark date.</param>
public sealed record PerformanceFeeBasisResult(
    PerformanceFeeMark Mark,
    DateOnly AsOf,
    decimal NetAssetsAtMark,
    decimal NetAssetsAsOf,
    decimal PerformanceSinceMark,
    decimal FeeAccruedSinceMark,
    decimal CapitalMovementSinceMark,
    decimal NavBeforeFee,
    decimal Hurdle)
{
    /// <summary>
    /// The first day before the stated opening balance date on which the ledger already reached the mark, otherwise the
    /// mark date when the ledger held net assets then, or null. Capital paid in after it counts as held at the mark.
    /// </summary>
    public (DateOnly Date, decimal NetAssets)? HeldBeforeOpening { get; init; }
}

/// <summary>
/// Measures a fund-level performance fee from the ledger so that only performance is charged.
/// Net assets move with income and with capital; the fee base is the net assets at the mark plus
/// the income earned since, so a subscription, redemption or distribution after the mark changes
/// neither the fee nor the mark comparison.
/// </summary>
/// <remarks>
/// A crystallization sets the next mark: the ledger's net assets at the close of the day it is
/// posted for, which already carry the crystallized fee as a liability. A journal counts only when a
/// fee above zero is booked since the previous mark, so taking accruals back never lowers the mark.
/// The latest unreversed crystallization after the schedule's own mark date, and before the measurement date,
/// supersedes the schedule terms. A crystallizing occurrence whose whole fee was already accrued posts
/// no journal; its date sets the mark in the same way, for as long as
/// the fee it settled is still booked. Because the mark is read from the ledger, a back-dated
/// correction before a crystallization restates that mark with the rest of the period.
/// </remarks>
public static class PerformanceFeeBasis
{
    /// <summary>Marks a journal posted outside the recurring runner as a crystallization for the named fund.</summary>
    public const string CrystallizationTag = "performanceFee.crystallized";
    public const string PerformanceFeeExpenseName = "Performance Fee Expense";

    /// <summary>Parses a <c>yyyyMMdd</c> schedule term such as 20251231.</summary>
    public static DateOnly ParseDateTerm(decimal value, string name)
    {
        return ReadDateTerm(value)
            ?? throw new InvalidOperationException($"The schedule term '{name}' must be a date written as yyyyMMdd, such as 20251231.");
    }

    /// <summary>Reads a <c>yyyyMMdd</c> schedule term, or null when the value is not a date.</summary>
    public static DateOnly? ReadDateTerm(decimal value) =>
        value == decimal.Truncate(value) && value is >= 19000101m and <= 99991231m
            && DateOnly.TryParseExact(value.ToString("0", CultureInfo.InvariantCulture), "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) ? date : null;

    /// <summary>Writes a date as the <c>yyyyMMdd</c> schedule term <see cref="ParseDateTerm"/> reads.</summary>
    public static decimal ToDateTerm(DateOnly date) => date.Year * 10_000 + date.Month * 100 + date.Day;

    /// <summary>
    /// The mark in force for a measurement on <paramref name="asOf"/>: set by the latest
    /// unreversed journal that crystallized a fee above zero after the terms' mark date and before
    /// <paramref name="asOf"/>, otherwise the terms.
    /// </summary>
    /// <param name="openingBalanceDate">
    /// The day the ledger's opening balance is posted, when the terms' mark was measured before the books start.
    /// </param>
    /// <param name="settledCrystallizations">
    /// Crystallizing occurrences that needed no journal. Such a date sets a mark only when a fee above zero was
    /// booked by then, and what is booked, with every later correction of it, is still the fee the occurrence settled.
    /// </param>
    /// <param name="isCrystallization">
    /// Recognises a crystallization journal of this fund, such as one posted from a crystallizing
    /// schedule. A journal tagged <see cref="CrystallizationTag"/> with the fund needs no recognising.
    /// </param>
    public static PerformanceFeeMark CurrentMark(IReadOnlyLedger ledger, string fundId, decimal termHighWaterMark, DateOnly termMarkDate,
        DateOnly asOf, Func<JournalEntry, bool>? isCrystallization = null, IEnumerable<SettledCrystallization>? settledCrystallizations = null,
        DateOnly? openingBalanceDate = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentException.ThrowIfNullOrWhiteSpace(fundId);
        if (termMarkDate >= asOf)
            throw new InvalidOperationException($"The high-water mark date {termMarkDate:yyyy-MM-dd} must be before the accrual date {asOf:yyyy-MM-dd}.");
        if (openingBalanceDate is { } opening && (opening < termMarkDate || opening >= asOf))
            throw new InvalidOperationException(
                $"The opening balance date {opening:yyyy-MM-dd} must not be before the high-water mark date {termMarkDate:yyyy-MM-dd} and must be before the accrual date {asOf:yyyy-MM-dd}.");

        var corrections = new Corrections(ledger.Journal);
        var mark = new PerformanceFeeMark(termHighWaterMark, termMarkDate, null) { OpeningBalanceDate = openingBalanceDate };
        var first = mark.ReadFrom;
        var closes = ledger.Journal.Where(entry => corrections.CanCrystallize(entry) && (IsTagged(entry, fundId) || isCrystallization?.Invoke(entry) == true))
            .Select(static entry => (Date: EffectiveDate(entry), JournalEntryId: (Guid?)entry.JournalEntryId, Settled: (SettledCrystallization?)null))
            .Concat((settledCrystallizations ?? []).Select(static item => (item.Date, JournalEntryId: (Guid?)null, Settled: (SettledCrystallization?)item)))
            .Where(item => item.Date > first && item.Date < asOf);
        var marks = new HashSet<DateOnly>();
        foreach (var close in closes.GroupBy(static item => item.Date).OrderBy(static group => group.Key))
        {
            // A crystallizing occurrence that only took accruals back crystallized nothing. Setting the
            // mark there would lower it after a loss and charge the recovery.
            var booked = PerformanceFeeJournals(ledger, EndOfDay(mark.ReadFrom), EndOfDay(close.Key)).ToArray();
            if (PerformanceFeeExpense(booked) <= 0m)
                continue;
            var journal = close.LastOrDefault(static item => item.JournalEntryId is not null).JournalEntryId;
            // Without a journal of its own, the crystallization stands on the fee it settled.
            if (journal is null && !close.Any(item => item.Settled is { } settled && Stands(settled, booked)))
                continue;
            marks.Add(close.Key);
            mark = new(LedgerFinancialStatementBuilder.NetAssetsAsOf(ledger, EndOfDay(close.Key)), close.Key, journal);
        }
        return mark;

        // Dates cannot tell: a correction can carry the date of its original, or be posted in a later period.
        bool Stands(SettledCrystallization settled, IReadOnlyList<JournalEntry> bookedSinceMark)
        {
            var entries = bookedSinceMark;
            if (settled.Fee is { } fee)
            {
                // It was measured from a crystallization that has itself fallen away.
                if (!fee.MeasuredFromTerms && fee.MeasuredFrom > first && !marks.Contains(fee.MeasuredFrom))
                    return false;
                entries = PerformanceFeeJournals(ledger, EndOfDay(fee.MeasuredFrom), EndOfDay(settled.Date)).ToArray();
            }
            return PerformanceFeeExpense(corrections.WithCorrections(entries, EndOfDay(asOf))) == (settled.Fee?.CumulativeFee ?? PerformanceFeeExpense(entries));
        }
    }

    /// <summary>
    /// Measures the flow-adjusted net assets before fee at the close of <paramref name="asOf"/>.
    /// </summary>
    /// <param name="hurdleAmount">A fixed hurdle in the fund currency.</param>
    /// <param name="hurdleRate">An annual simple rate earned on the mark since the mark date; zero for none.</param>
    /// <param name="yearBasisDays">Day-count basis for the rate hurdle; required when the rate is positive.</param>
    /// <param name="currency">Rounds the rate hurdle to the currency's minor units.</param>
    public static PerformanceFeeBasisResult Measure(IReadOnlyLedger ledger, PerformanceFeeMark mark, DateOnly asOf,
        decimal hurdleAmount, decimal hurdleRate = 0m, int? yearBasisDays = null, string? currency = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(mark);
        if (mark.MarkDate >= asOf)
            throw new InvalidOperationException($"The high-water mark date {mark.MarkDate:yyyy-MM-dd} must be before the accrual date {asOf:yyyy-MM-dd}.");
        if (hurdleAmount < 0m || hurdleRate < 0m)
            throw new InvalidOperationException("The hurdle cannot be negative.");
        if (hurdleRate > 0m && yearBasisDays is not (360 or 365 or 366))
            throw new InvalidOperationException("A rate hurdle needs the schedule term 'yearBasisDays' of 360, 365 or 366.");

        if (mark.ReadFrom >= asOf)
            throw new InvalidOperationException($"The opening balance date {mark.ReadFrom:yyyy-MM-dd} must be before the accrual date {asOf:yyyy-MM-dd}.");

        var markClose = EndOfDay(mark.ReadFrom);
        var close = EndOfDay(asOf);
        var atMark = LedgerFinancialStatementBuilder.NetAssetsAsOf(ledger, markClose);
        RequireBooksAtMark(ledger, mark, atMark, markClose, close);
        var now = LedgerFinancialStatementBuilder.NetAssetsAsOf(ledger, close);
        var income = LedgerFinancialStatementBuilder.BuildIncomeStatementForPeriod(ledger, markClose, close).NetIncome;
        var feeAccrued = PerformanceFeeExpense(PerformanceFeeJournals(ledger, markClose, close));
        var performance = income + feeAccrued;
        var rateHurdle = hurdleRate <= 0m ? 0m
            : LedgerCurrencyRounding.RoundCurrency(mark.HighWaterMark * hurdleRate * (asOf.DayNumber - mark.MarkDate.DayNumber) / yearBasisDays!.Value,
                currency ?? "USD");
        return new(mark, asOf, atMark, now, performance, feeAccrued, now - atMark - income, atMark + performance, hurdleAmount + rateHurdle)
        { HeldBeforeOpening = HeldBeforeOpening(ledger, mark) };
    }

    /// <summary>Net assets at the close of a crystallization, after the crystallized fee: the next mark.</summary>
    public static decimal MarkAfterCrystallization(PerformanceFeeBasisResult basis, decimal cumulativeFee)
    {
        ArgumentNullException.ThrowIfNull(basis);
        // Net assets before any fee since the mark, less the fee now payable for the whole period.
        return basis.NetAssetsAsOf + basis.FeeAccruedSinceMark - cumulativeFee;
    }

    /// <summary>The tags that mark a journal posted outside the recurring runner as a crystallization.</summary>
    public static IReadOnlyDictionary<string, string> CrystallizationTags(string fundId) =>
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [CrystallizationTag] = fundId.Trim() };

    private static (DateOnly Date, decimal NetAssets)? HeldBeforeOpening(IReadOnlyLedger ledger, PerformanceFeeMark mark)
    {
        if (mark.ReadFrom <= mark.MarkDate)
            return null;
        var held = ledger.Journal.Select(static entry => DateOnly.FromDateTime(entry.Timestamp.UtcDateTime))
            .Where(date => date > mark.MarkDate && date < mark.ReadFrom).Append(mark.MarkDate).Distinct().Order()
            .Select(date => (Date: date, NetAssets: LedgerFinancialStatementBuilder.NetAssetsAsOf(ledger, EndOfDay(date)))).Where(static day => day.NetAssets > 0m).ToArray();
        return held.Where(day => day.NetAssets >= mark.HighWaterMark || day.Date == mark.MarkDate)
            .OrderByDescending(day => day.NetAssets >= mark.HighWaterMark).Select(static day => ((DateOnly, decimal)?)day).FirstOrDefault();
    }

    /// <summary>
    /// Refuses to compare a mark with books that did not exist yet. Reading an unopened ledger as net
    /// assets of zero would put the fund far below its mark and lose the fee without a word. A mark of
    /// zero is exempt: it states that the fund held nothing, which is what the ledger says.
    /// </summary>
    private static void RequireBooksAtMark(IReadOnlyLedger ledger, PerformanceFeeMark mark, decimal atMark, DateTimeOffset markClose, DateTimeOffset close)
    {
        if (mark.HighWaterMark <= 0m || atMark >= mark.HighWaterMark)
            return;
        var later = ledger.Journal.Where(entry => entry.Timestamp > markClose && entry.Timestamp <= close).ToArray();
        var openings = later.Where(IsOpeningBalance).Select(static entry => DateOnly.FromDateTime(entry.Timestamp.UtcDateTime)).Distinct().Order().ToArray();
        // Books brought in over several days are complete once they reach the mark; what follows is new capital. When
        // they never reach it, they are complete on the last day at the latest.
        DateOnly? completed = openings.Length == 0 ? null
            : openings.Select(static date => (DateOnly?)date).FirstOrDefault(date => LedgerFinancialStatementBuilder.NetAssetsAsOf(ledger, EndOfDay(date!.Value)) >= mark.HighWaterMark) ?? openings[^1];
        DateOnly? opened;
        string reason, confirm = "";
        if (atMark <= 0m)
        {
            reason = ledger.Journal.Any(entry => entry.Timestamp <= markClose)
                ? FormattableString.Invariant($"The ledger states net assets of {atMark:0.00##} at the close of {mark.ReadFrom:yyyy-MM-dd}")
                : FormattableString.Invariant($"The ledger holds no journal by the close of {mark.ReadFrom:yyyy-MM-dd}");
            opened = later.Select(static entry => DateOnly.FromDateTime(entry.Timestamp.UtcDateTime)).Distinct().Order()
                .Select(static date => (DateOnly?)date).FirstOrDefault(date => LedgerFinancialStatementBuilder.NetAssetsAsOf(ledger, EndOfDay(date!.Value)) > 0m);
            if (opened is { } first && first < completed && LedgerFinancialStatementBuilder.NetAssetsAsOf(ledger, EndOfDay(first)) < mark.HighWaterMark)
            {
                opened = completed;
                confirm = IfNewCapital(OpeningDays(completed.Value).Append(first));
            }
        }
        else if (completed is not null && mark.OpeningBalanceDate != mark.MarkDate)
        {
            // Below the mark with an opening balance still to come: the shortfall may only be the part
            // of the books not brought in yet. Stating the opening date as the mark date itself says it is not.
            opened = completed;
            reason = FormattableString.Invariant(
                $"The ledger states net assets of {atMark:0.00##} at the close of {mark.ReadFrom:yyyy-MM-dd} and an opening balance was posted after it, on {opened:yyyy-MM-dd}");
            confirm = mark.ReadFrom == mark.MarkDate
                ? FormattableString.Invariant($" If it is new capital and the books were complete before it, state 'openingBalanceDate' as {mark.MarkDate:yyyyMMdd}.")
                : "";
            confirm += IfNewCapital(OpeningDays(completed.Value).Concat(mark.ReadFrom == mark.MarkDate ? [] : [mark.ReadFrom]));
        }
        else
        {
            return;
        }
        var state = opened is { } date
            ? FormattableString.Invariant($"state the schedule term 'openingBalanceDate' as {date:yyyyMMdd}, {(confirm.Length == 0 ? "the day the books were complete" : "if the opening balances posted through that day complete the books the mark was measured on")}")
            : "state the schedule term 'openingBalanceDate' once it is posted";
        throw new InvalidOperationException(FormattableString.Invariant(
            $"{reason}, so performance since the high-water mark {mark.HighWaterMark:0.00##} cannot be measured. Date the opening balance on or before {mark.ReadFrom:yyyy-MM-dd}, or {state}.{confirm}"));

        // Including days before a stated opening date, which may itself be the wrong one.
        IEnumerable<DateOnly> OpeningDays(DateOnly before) => ledger.Journal.Where(IsOpeningBalance)
            .Select(static entry => DateOnly.FromDateTime(entry.Timestamp.UtcDateTime)).Where(day => day > mark.MarkDate && day < before);

        // Below the mark, the ledger cannot tell which of these days the books were complete on.
        static string IfNewCapital(IEnumerable<DateOnly> complete)
        {
            const string both = "state 'highWaterMarkDate' and 'openingBalanceDate' both as";
            var days = complete.Distinct().Order().ToArray();
            return days.Length switch
            {
                0 => "",
                1 => FormattableString.Invariant($" If what was posted after {days[0]:yyyy-MM-dd} is new capital and the books were complete that day, {both} {days[0]:yyyyMMdd}."),
                _ => $" If the books were already complete on an earlier one of these days and what was posted after it is new capital, {both} that day: {string.Join(", ", days.Select(static day => day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)))}."
            };
        }
    }

    // The import names its journals "Opening balances from ..."; the workbench keeps that text but not the activity type.
    private static bool IsOpeningBalance(JournalEntry entry) =>
        string.Equals(entry.Metadata.ActivityType, "portfolio-opening", StringComparison.OrdinalIgnoreCase)
        || entry.Description.StartsWith("Opening balance", StringComparison.OrdinalIgnoreCase);

    private static bool IsTagged(JournalEntry entry, string fundId) =>
        string.Equals(entry.Metadata.Tags?.GetValueOrDefault(CrystallizationTag)?.Trim(), fundId.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Which journals correct others. A reversal names its original in a reversal tag, or, when posted
    /// by the journal workbench, only as its source journal with lines that cancel it. A source link
    /// whose lines do not cancel is a rebook, which leaves the original in effect.
    /// </summary>
    private sealed class Corrections
    {
        private readonly HashSet<Guid> _corrections = [];
        private readonly ILookup<Guid, Guid> _reversals;
        private readonly ILookup<Guid, JournalEntry> _correctionsOf;

        public Corrections(IReadOnlyList<JournalEntry> journal)
        {
            var byId = journal.ToDictionary(static entry => entry.JournalEntryId);
            var reversals = new List<(Guid Original, Guid Reversal)>();
            var links = new List<(Guid Original, JournalEntry Correction)>();
            foreach (var entry in journal)
            {
                var tagged = Link(entry, LedgerJournalReversal.ReversalOfTag) ?? Link(entry, "reversalOfJournalEntryId");
                if ((tagged ?? Link(entry, "sourceJournalEntryId")) is not { } target)
                    continue;
                _corrections.Add(entry.JournalEntryId);
                links.Add((target, entry));
                if (tagged is not null || byId.TryGetValue(target, out var original) && Cancels(entry, original))
                    reversals.Add((target, entry.JournalEntryId));
            }
            _reversals = reversals.ToLookup(static pair => pair.Original, static pair => pair.Reversal);
            _correctionsOf = links.ToLookup(static pair => pair.Original, static pair => pair.Correction);
        }

        /// <summary>Whether the journal is an original still in effect; a correction never sets a mark itself.</summary>
        public bool CanCrystallize(JournalEntry entry) => !_corrections.Contains(entry.JournalEntryId) && !IsReversed(entry.JournalEntryId, []);

        /// <summary>The journals with every reversal and rebook of them posted by then, and the corrections of those.</summary>
        public IReadOnlyCollection<JournalEntry> WithCorrections(IEnumerable<JournalEntry> journals, DateTimeOffset through)
        {
            var found = journals.ToDictionary(static entry => entry.JournalEntryId);
            var open = new Queue<Guid>(found.Keys);
            while (open.TryDequeue(out var id))
                foreach (var correction in _correctionsOf[id].Where(entry => entry.Timestamp <= through))
                    if (found.TryAdd(correction.JournalEntryId, correction))
                        open.Enqueue(correction.JournalEntryId);
            return found.Values;
        }

        // Reversing a reversal puts the original back in effect. The path guards against a cycle in retained tags.
        private bool IsReversed(Guid id, HashSet<Guid> path)
        {
            if (!path.Add(id))
                return false;
            var reversed = _reversals[id].Any(reversal => !IsReversed(reversal, path));
            path.Remove(id);
            return reversed;
        }

        private static Guid? Link(JournalEntry entry, string tag) =>
            Guid.TryParse(entry.Metadata.Tags?.GetValueOrDefault(tag), out var id) && id != Guid.Empty && id != entry.JournalEntryId ? id : null;

        private static bool Cancels(JournalEntry correction, JournalEntry original) =>
            correction.Lines.Concat(original.Lines).GroupBy(static line => line.Account)
                .All(static group => group.Sum(static line => line.Debit - line.Credit) == 0m);
    }

    private static DateOnly EffectiveDate(JournalEntry entry) =>
        entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(entry.Timestamp.UtcDateTime);

    private static IEnumerable<JournalEntry> PerformanceFeeJournals(IReadOnlyLedger ledger, DateTimeOffset start, DateTimeOffset end) =>
        ledger.Journal.Where(entry => entry.Timestamp > start && entry.Timestamp <= end
            && !LedgerFinancialStatementBuilder.IsClosingTransfer(entry, null, null) && entry.Lines.Any(IsPerformanceFeeExpense));

    private static decimal PerformanceFeeExpense(IEnumerable<JournalEntry> journals) =>
        journals.SelectMany(static entry => entry.Lines).Where(IsPerformanceFeeExpense).Sum(static line => line.Debit - line.Credit);

    private static bool IsPerformanceFeeExpense(LedgerEntry line) =>
        line.Account.AccountType == LedgerAccountType.Expense
            && string.Equals(line.Account.Name, PerformanceFeeExpenseName, StringComparison.OrdinalIgnoreCase);

    private static DateTimeOffset EndOfDay(DateOnly date) => new(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
}
