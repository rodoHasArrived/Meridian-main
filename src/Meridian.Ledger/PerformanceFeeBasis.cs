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
/// posted for, which already carry the crystallized fee as a liability. The latest unreversed
/// crystallization after the schedule's own mark date, and before the measurement date,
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
        if (value != decimal.Truncate(value) || value is < 19000101m or > 99991231m
            || !DateOnly.TryParseExact(value.ToString("0", CultureInfo.InvariantCulture), "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
            throw new InvalidOperationException($"The schedule term '{name}' must be a date written as yyyyMMdd, such as 20251231.");
        return date;
    }

    /// <summary>
    /// The mark in force for a measurement on <paramref name="asOf"/>: set by the latest
    /// unreversed crystallization journal dated after the terms' mark date and before
    /// <paramref name="asOf"/>, otherwise the terms.
    /// </summary>
    /// <param name="isCrystallization">
    /// Recognises a crystallization journal of this fund, such as one posted from a crystallizing
    /// schedule. A journal tagged <see cref="CrystallizationTag"/> with the fund is always one.
    /// </param>
    public static PerformanceFeeMark CurrentMark(IReadOnlyLedger ledger, string fundId, decimal termHighWaterMark, DateOnly termMarkDate,
        DateOnly asOf, Func<JournalEntry, bool>? isCrystallization = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentException.ThrowIfNullOrWhiteSpace(fundId);
        if (termMarkDate >= asOf)
            throw new InvalidOperationException($"The high-water mark date {termMarkDate:yyyy-MM-dd} must be before the accrual date {asOf:yyyy-MM-dd}.");

        var reversed = ledger.Journal.Select(ReversedJournal).Where(static id => id is not null).Select(static id => id!.Value).ToHashSet();

        JournalEntry? latest = null;
        var latestDate = termMarkDate;
        foreach (var entry in ledger.Journal)
        {
            var date = EffectiveDate(entry);
            if (date <= termMarkDate || date >= asOf || date < latestDate || reversed.Contains(entry.JournalEntryId) || ReversedJournal(entry) is not null)
                continue;
            var tagged = string.Equals(entry.Metadata.Tags?.GetValueOrDefault(CrystallizationTag)?.Trim(), fundId.Trim(), StringComparison.OrdinalIgnoreCase);
            if (!tagged && isCrystallization?.Invoke(entry) != true)
                continue;
            (latest, latestDate) = (entry, date);
        }
        return latest is null
            ? new(termHighWaterMark, termMarkDate, null)
            : new(NetAssets(ledger, EndOfDay(latestDate)), latestDate, latest.JournalEntryId);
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

    // A reversal names its original under either tag; it is never a crystallization itself.
    private static Guid? ReversedJournal(JournalEntry entry)
    {
        var tags = entry.Metadata.Tags;
        foreach (var tag in (string[])[LedgerJournalReversal.ReversalOfTag, "reversalOfJournalEntryId"])
            if (Guid.TryParse(tags?.GetValueOrDefault(tag), out var id) && id != Guid.Empty)
                return id;
        return null;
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
