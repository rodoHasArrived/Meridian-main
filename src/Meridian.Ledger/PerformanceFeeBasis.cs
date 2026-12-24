using System.Globalization;
using Meridian.Contracts.Ledger;

namespace Meridian.Ledger;

/// <summary>
/// The high-water mark a performance fee is measured against: its level and the close at which it
/// was set. <see cref="JournalEntryId"/> names the crystallization journal that set it, or is null
/// when the mark comes from the schedule terms.
/// </summary>
public sealed record PerformanceFeeMark(decimal HighWaterMark, DateOnly MarkDate, Guid? JournalEntryId);

/// <summary>
/// What a performance fee is measured on between the close of the mark date and the close of
/// <see cref="AsOf"/>.
/// </summary>
/// <param name="NetAssetsAtMark">Ledger net assets at the close of the mark date.</param>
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
    decimal Hurdle);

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
/// supersedes the schedule terms. Because the mark is read from the ledger, a back-dated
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
    /// <param name="isCrystallization">
    /// Recognises a crystallization journal of this fund, such as one posted from a crystallizing
    /// schedule. A journal tagged <see cref="CrystallizationTag"/> with the fund needs no recognising.
    /// </param>
    public static PerformanceFeeMark CurrentMark(IReadOnlyLedger ledger, string fundId, decimal termHighWaterMark, DateOnly termMarkDate,
        DateOnly asOf, Func<JournalEntry, bool>? isCrystallization = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentException.ThrowIfNullOrWhiteSpace(fundId);
        if (termMarkDate >= asOf)
            throw new InvalidOperationException($"The high-water mark date {termMarkDate:yyyy-MM-dd} must be before the accrual date {asOf:yyyy-MM-dd}.");

        var corrections = new Corrections(ledger.Journal);
        var mark = new PerformanceFeeMark(termHighWaterMark, termMarkDate, null);
        foreach (var close in ledger.Journal.Where(entry => EffectiveDate(entry) is var date && date > termMarkDate && date < asOf
                && corrections.CanCrystallize(entry) && (IsTagged(entry, fundId) || isCrystallization?.Invoke(entry) == true))
            .GroupBy(EffectiveDate).OrderBy(static group => group.Key))
        {
            // A crystallizing occurrence that only took accruals back crystallized nothing. Setting the
            // mark there would lower it after a loss and charge the recovery.
            if (PerformanceFeeExpense(ledger, EndOfDay(mark.MarkDate), EndOfDay(close.Key)) > 0m)
                mark = new(NetAssets(ledger, EndOfDay(close.Key)), close.Key, close.Last().JournalEntryId);
        }
        return mark;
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

        var markClose = EndOfDay(mark.MarkDate);
        var close = EndOfDay(asOf);
        var atMark = NetAssets(ledger, markClose);
        var now = NetAssets(ledger, close);
        var income = LedgerFinancialStatementBuilder.BuildIncomeStatementForPeriod(ledger, markClose, close).NetIncome;
        var feeAccrued = PerformanceFeeExpense(ledger, markClose, close);
        var performance = income + feeAccrued;
        var rateHurdle = hurdleRate <= 0m ? 0m
            : LedgerCurrencyRounding.RoundCurrency(mark.HighWaterMark * hurdleRate * (asOf.DayNumber - mark.MarkDate.DayNumber) / yearBasisDays!.Value,
                currency ?? "USD");
        return new(mark, asOf, atMark, now, performance, feeAccrued, now - atMark - income, atMark + performance, hurdleAmount + rateHurdle);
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

        public Corrections(IReadOnlyList<JournalEntry> journal)
        {
            var byId = journal.ToDictionary(static entry => entry.JournalEntryId);
            var reversals = new List<(Guid Original, Guid Reversal)>();
            foreach (var entry in journal)
            {
                var tagged = Link(entry, LedgerJournalReversal.ReversalOfTag) ?? Link(entry, "reversalOfJournalEntryId");
                if ((tagged ?? Link(entry, "sourceJournalEntryId")) is not { } target)
                    continue;
                _corrections.Add(entry.JournalEntryId);
                if (tagged is not null || byId.TryGetValue(target, out var original) && Cancels(entry, original))
                    reversals.Add((target, entry.JournalEntryId));
            }
            _reversals = reversals.ToLookup(static pair => pair.Original, static pair => pair.Reversal);
        }

        /// <summary>Whether the journal is an original still in effect; a correction never sets a mark itself.</summary>
        public bool CanCrystallize(JournalEntry entry) => !_corrections.Contains(entry.JournalEntryId) && !IsReversed(entry.JournalEntryId, []);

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

    private static decimal NetAssets(IReadOnlyLedger ledger, DateTimeOffset asOf)
    {
        var statements = LedgerFinancialStatementBuilder.BuildAsOf(ledger, asOf);
        return statements.TotalAssets - statements.TotalLiabilities;
    }

    private static decimal PerformanceFeeExpense(IReadOnlyLedger ledger, DateTimeOffset start, DateTimeOffset end) =>
        ledger.Journal.Where(entry => entry.Timestamp > start && entry.Timestamp <= end
                && !LedgerFinancialStatementBuilder.IsClosingTransfer(entry, null, null))
            .SelectMany(static entry => entry.Lines)
            .Where(static line => line.Account.AccountType == LedgerAccountType.Expense
                && string.Equals(line.Account.Name, PerformanceFeeExpenseName, StringComparison.OrdinalIgnoreCase))
            .Sum(static line => line.Debit - line.Credit);

    private static DateTimeOffset EndOfDay(DateOnly date) => new(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
}
