namespace Meridian.Tests.SyntheticFinance.Treasury;

/// <summary>One scheduled receipt from a holding, split into interest and principal.</summary>
public sealed record SyntheticExpectedReceipt(string HoldingId, DateOnly Date, decimal Interest, decimal Principal);

/// <summary>One monthly funding bucket in one currency. A null closing figure is unavailable, not zero.</summary>
public sealed record SyntheticExpectedBucket(DateOnly Start, DateOnly End, decimal Receipts, decimal KnownPayments,
    int UnavailablePayments, decimal? Closing, bool BelowMinimum);

/// <summary>Cumulative settled liquidity in one currency, never converted or netted with another.</summary>
public sealed record SyntheticExpectedLiquidity(string Currency, decimal? Opening, IReadOnlyList<SyntheticExpectedBucket> Buckets,
    DateOnly? FirstShortfallBucketEnd, decimal? LargestShortfall, decimal? Closing, bool IsComplete);

public sealed record SyntheticTreasuryExpectation(IReadOnlyList<SyntheticExpectedReceipt> Receipts,
    IReadOnlyList<SyntheticExpectedLiquidity> Liquidity)
{
    public SyntheticExpectedLiquidity For(string currency) => Liquidity.Single(l => l.Currency == currency);
}

/// <summary>
/// Independent expected outcome for a <see cref="SyntheticTreasuryWorld"/>. It shares no code with
/// <c>ContractualCashFlowEngine</c>, <c>AssetLiabilityEngine</c> or the schedule kernel and is
/// deliberately narrow: whole-month coupon periods on 30/360 (so each accrual fraction is
/// PaymentMonths / 12 exactly), repayments only on coupon dates, monthly buckets from the first of
/// a month. Anything outside that scope is refused rather than approximated.
/// </summary>
public static class SyntheticTreasuryOracle
{
    public static SyntheticTreasuryExpectation Expect(SyntheticTreasuryWorld world)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (world.AnalysisStart.Day != 1)
            throw new NotSupportedException("The oracle ladders calendar months, so the analysis must start on the first of a month.");

        var receipts = world.Holdings.SelectMany(Receipts).ToArray();
        var liquidity = world.Currencies().Select(c => Ladder(world, c, receipts)).ToArray();
        return new(receipts, liquidity);
    }

    /// <summary>Coupon on the face outstanding at the start of each period, then that date's repayment.</summary>
    public static IReadOnlyList<SyntheticExpectedReceipt> Receipts(SyntheticFixedRateHolding holding)
    {
        if (holding.PaymentMonths <= 0 || 12 % holding.PaymentMonths != 0)
            throw new NotSupportedException("The oracle supports regular coupon frequencies that divide a year.");
        if (holding.IssueDate.Day > 28 || holding.MaturityDate.Day != holding.IssueDate.Day)
            throw new NotSupportedException("The oracle needs whole-month 30/360 periods with a stable day of month.");

        var repayments = holding.PrincipalRepayments.GroupBy(r => r.Date).ToDictionary(g => g.Key, g => g.Sum(r => r.Amount));
        var accrualFraction = holding.PaymentMonths / 12m;
        var outstanding = holding.Face;
        var rows = new List<SyntheticExpectedReceipt>();
        var periodStart = holding.IssueDate;
        while (periodStart < holding.MaturityDate)
        {
            var paymentDate = periodStart.AddMonths(holding.PaymentMonths);
            if (paymentDate > holding.MaturityDate)
                throw new NotSupportedException("The oracle does not model a short final period.");
            var interest = outstanding * holding.AnnualCouponRate * accrualFraction;
            var principal = paymentDate == holding.MaturityDate ? outstanding : repayments.GetValueOrDefault(paymentDate);
            if (principal > outstanding)
                throw new InvalidOperationException($"Repayments exceed the outstanding face of {holding.HoldingId}.");
            rows.Add(new(holding.HoldingId, paymentDate, interest, principal));
            outstanding -= principal;
            periodStart = paymentDate;
        }

        var stray = repayments.Keys.Where(d => rows.All(r => r.Date != d)).ToArray();
        if (stray.Length > 0)
            throw new NotSupportedException("The oracle only supports repayments on coupon dates.");
        return rows;
    }

    private static SyntheticExpectedLiquidity Ladder(SyntheticTreasuryWorld world, string currency,
        IReadOnlyList<SyntheticExpectedReceipt> receipts)
    {
        var openings = world.OpeningCash.Where(c => c.Currency == currency).ToArray();
        var opening = openings.Length == 1 ? openings[0].Amount : (decimal?)null;
        var minimum = openings.Length == 1 ? openings[0].MinimumReserve : 0m;
        var holdingCurrency = world.Holdings.ToDictionary(h => h.HoldingId, h => h.Currency, StringComparer.Ordinal);
        var currencyReceipts = receipts
            .Where(r => holdingCurrency[r.HoldingId] == currency && r.Date > world.AnalysisStart && r.Date <= world.HorizonEnd)
            .ToArray();
        var obligations = world.Obligations.Where(o => o.Currency == currency).ToArray();

        var buckets = new List<SyntheticExpectedBucket>();
        var closing = opening;
        DateOnly? firstShortfall = null;
        decimal? largest = null;
        for (var month = 0; ; month++)
        {
            var start = world.AnalysisStart.AddMonths(month);
            if (start > world.HorizonEnd)
                break;
            var end = world.AnalysisStart.AddMonths(month + 1).AddDays(-1);
            if (end > world.HorizonEnd)
                end = world.HorizonEnd;

            var receiptTotal = currencyReceipts.Where(r => r.Date >= start && r.Date <= end).Sum(r => r.Interest + r.Principal);
            // Anything already due when the analysis starts is payable in the first bucket.
            var due = obligations.Where(o => (month == 0 || o.DueDate >= start) && o.DueDate <= end).ToArray();
            var known = due.Where(o => o.Amount is not null).Sum(o => o.Amount!.Value);
            var unavailable = due.Count(o => o.Amount is null);
            closing = closing is { } c && unavailable == 0 ? c + receiptTotal - known : null;
            var below = closing is { } value && value < minimum;
            if (below)
            {
                firstShortfall ??= end;
                largest = Math.Max(largest ?? 0m, minimum - closing!.Value);
            }
            buckets.Add(new(start, end, receiptTotal, known, unavailable, closing, below));
        }

        var complete = openings.Length == 1 && buckets.All(b => b.UnavailablePayments == 0);
        return new(currency, opening, buckets, firstShortfall, largest, buckets.LastOrDefault()?.Closing, complete);
    }
}
