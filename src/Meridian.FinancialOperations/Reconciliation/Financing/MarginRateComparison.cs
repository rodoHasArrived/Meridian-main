using System.Globalization;
using System.Numerics;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.Reconciliation.Financing;

/// <summary>
/// One confirmed statement charge, same-link daily loan reports, and two exact SOFR Index dates.
/// Nothing is carried forward. Quotients are rounded only for display, ties to even.
/// </summary>
public static class MarginRateComparison
{
    public static string? Refusal(MarginRateComparisonRequest request, MarginLoanAccountHistoryDto account,
        MarginInterestChargeDto charge, DateOnly today)
    {
        if (account.FundAccountId != request.FundAccountId || account.LinkId != request.LinkId ||
            request.LinkId == Guid.Empty || !string.Equals(account.Environment, "live", StringComparison.OrdinalIgnoreCase))
            return "Select an explicitly linked live broker account.";
        if (!request.ConfirmLiveStatementAccount || !request.ConfirmPeriodAndAct360 || request.FirstDay == default || request.LastDay < request.FirstDay ||
            request.LastDay >= today || request.LastDay.DayNumber - request.FirstDay.DayNumber >= 366 ||
            request.ChargedOn < request.LastDay || request.ChargedOn > today)
            return "Confirm a completed ACT/360 statement period of up to 366 days ending by the charge date.";
        if (string.IsNullOrWhiteSpace(charge.Version) || request.ChargeVersion != charge.Version ||
            request.ChargedOn != DateOnly.FromDateTime(charge.ChargedAtUtc.UtcDateTime) ||
            !decimal.TryParse(charge.SignedAmount, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var amount) || amount >= 0m)
            return "Review the original USD margin interest debit again.";
        if (!account.HistoryReadable || account.UnreadableLineCount > 0)
            return "Part of the loan history could not be read. Restore the original reports first.";
        var count = request.LastDay.DayNumber - request.FirstDay.DayNumber + 1;
        if (account.Days.Count != count || !account.Days.Select(day => day.Date)
                .SequenceEqual(Enumerable.Range(0, count).Select(request.FirstDay.AddDays)))
            return "A loan report is required for every calendar day of the confirmed period. Missing days stay unknown.";
        if (account.Days.Any(day => !day.CompleteUsdLoanBasis || !day.IsComplete || day.Loan is null or < 0m ||
            day.Currency != "USD" || day.ReportCount < 1 || DateOnly.FromDateTime(day.ReportedAt.UtcDateTime) != day.Date))
            return "Each day needs a complete USD loan report with known zero short exposure and consistent currency.";
        return account.Days.All(day => day.Loan == 0m) ? "A rate cannot be computed with no reported borrowing." : null;
    }

    public static MarginRateComparisonDto? Compare(MarginRateComparisonRequest request,
        MarginLoanAccountHistoryDto account, MarginInterestChargeDto charge, DateOnly today,
        IReadOnlyList<SecurityRateObservationDto> levels)
    {
        if (Refusal(request, account, charge, today) is not null)
            return null;
        var end = request.LastDay.AddDays(1);
        var byDate = levels.Where(o => o.ObservationDate == request.FirstDay || o.ObservationDate == end)
            .OrderBy(o => o.ObservationDate).ToArray();
        if (byDate.Length != 2 || byDate[0].ObservationDate != request.FirstDay || byDate[1].ObservationDate != end ||
            byDate.Any(row => row.Provider != "nyfed" || row.SeriesId != "SOFRINDEX" || row.Currency != "USD" ||
                row.Kind != SecurityRateObservationKind.ObservedFixing || row.Unit != SecurityRateUnit.IndexLevel ||
                row.Value <= 0m || row.RetrievedAt == default || DateOnly.FromDateTime(row.RetrievedAt.UtcDateTime) < row.ObservationDate))
            return null;

        static SofrIndexLevelDto Point(SecurityRateObservationDto row) => new(row.ObservationDate,
            row.Value.ToString(CultureInfo.InvariantCulture), row.RetrievedAt, row.Transformation);
        // Fixed 10^-28 units retain cents even when summing loans of very different magnitudes.
        var loanDays = account.Days.Aggregate(BigInteger.Zero, (sum, day) => sum + Units(day.Loan!.Value));
        var debit = -Units(decimal.Parse(charge.SignedAmount, CultureInfo.InvariantCulture));
        var opening = Units(byDate[0].Value);
        var closing = Units(byDate[1].Value);
        var annualCharge = debit * 36000;
        var annualChange = (closing - opening) * 36000;
        var indexBasis = opening * account.Days.Count;
        return new(account.FundAccountId, request.LinkId, charge, request.FirstDay, request.LastDay, account.Days,
            Format(loanDays, 28).TrimEnd('0').TrimEnd('.'), Divide(annualCharge, loanDays, 6),
            Point(byDate[0]), Point(byDate[1]), Divide(annualChange, indexBasis, 6),
            Divide(100 * (annualCharge * indexBasis - annualChange * loanDays), loanDays * indexBasis, 4),
            [
                "The operator confirmed the live statement account, one charge and its inclusive UTC dates on an ACT/360 basis.",
                "Each day uses the last reported net loan. It can differ from the closing or billable balance, especially for multicurrency accounts.",
                "The benchmark is the compounded SOFR Index return for the period at constant principal. The charge rate uses actual reported loan-days.",
                "A difference is an observation only. It does not establish a contractual spread, overcharge or amount to post."
            ]);
    }

    private static BigInteger Units(decimal value)
    {
        var bits = decimal.GetBits(value);
        var units = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        return (value < 0m ? -units : units) * BigInteger.Pow(10, 28 - value.Scale);
    }

    private static string Divide(BigInteger numerator, BigInteger denominator, int decimals)
    {
        var rounded = BigInteger.DivRem(BigInteger.Abs(numerator) * BigInteger.Pow(10, decimals), denominator, out var remainder);
        if (2 * remainder > denominator || (2 * remainder == denominator && !rounded.IsEven))
            rounded++;
        return Format(numerator.Sign < 0 ? -rounded : rounded, decimals);
    }

    private static string Format(BigInteger value, int decimals)
    {
        var digits = BigInteger.Abs(value).ToString(CultureInfo.InvariantCulture).PadLeft(decimals + 1, '0');
        return (value.Sign < 0 ? "-" : "") + digits.Insert(digits.Length - decimals, ".");
    }
}
