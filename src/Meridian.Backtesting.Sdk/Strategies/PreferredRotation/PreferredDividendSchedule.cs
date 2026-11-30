namespace Meridian.Backtesting.Sdk.Strategies.PreferredRotation;

/// <summary>
/// Builds the fixed-coupon cash dividend events a raw-price backtest of a preferred share needs,
/// for use as <see cref="BacktestRequest.AssetEvents"/>.
/// </summary>
/// <remarks>
/// This is a schedule generator, not a record of what the issuer paid. A preferred's dividends
/// can be suspended or deferred (PG&amp;E's were, from 2018), so pass <c>suspendedFrom</c> /
/// <c>suspendedTo</c> for known suspensions, or supply actual corporate actions instead when
/// they are available.
/// </remarks>
public static class PreferredDividendSchedule
{
    /// <summary>
    /// Returns one dividend event per payment date in [<paramref name="from"/>, <paramref name="to"/>],
    /// each paying <paramref name="annualCouponPerShare"/> divided by the number of payment months.
    /// </summary>
    /// <param name="symbol">Symbol the events apply to.</param>
    /// <param name="annualCouponPerShare">Annual cash coupon per share (for example 1.50 for 6% of $25 par).</param>
    /// <param name="from">Inclusive first date.</param>
    /// <param name="to">Inclusive last date.</param>
    /// <param name="paymentMonths">Calendar months in which a payment falls; defaults to February, May, August, November.</param>
    /// <param name="paymentDay">Day of month of each payment, clamped to the month's length.</param>
    /// <param name="suspendedFrom">Inclusive first date of a suspension during which nothing is paid.</param>
    /// <param name="suspendedTo">Inclusive last date of the suspension; open-ended when null.</param>
    public static IReadOnlyList<AssetEvent> Create(
        string symbol,
        decimal annualCouponPerShare,
        DateOnly from,
        DateOnly to,
        IReadOnlyList<int>? paymentMonths = null,
        int paymentDay = 15,
        DateOnly? suspendedFrom = null,
        DateOnly? suspendedTo = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(annualCouponPerShare);
        ArgumentOutOfRangeException.ThrowIfLessThan(paymentDay, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(paymentDay, 31);

        var months = (paymentMonths ?? [2, 5, 8, 11]).Distinct().Order().ToArray();
        if (months.Length == 0 || months[0] < 1 || months[^1] > 12)
            throw new ArgumentOutOfRangeException(nameof(paymentMonths), "Payment months must be between 1 and 12.");

        var cashPerShare = annualCouponPerShare / months.Length;
        var events = new List<AssetEvent>();
        for (var year = from.Year; year <= to.Year; year++)
        {
            foreach (var month in months)
            {
                var date = new DateOnly(year, month, Math.Min(paymentDay, DateTime.DaysInMonth(year, month)));
                if (date < from || date > to)
                    continue;
                if (suspendedFrom is not null && date >= suspendedFrom && (suspendedTo is null || date <= suspendedTo))
                    continue;

                events.Add(new AssetEvent(
                    new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)),
                    symbol.Trim().ToUpperInvariant(),
                    AssetEventType.Dividend,
                    CashPerShare: cashPerShare,
                    Description: "Scheduled preferred dividend"));
            }
        }

        return events;
    }
}
