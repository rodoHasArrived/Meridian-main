namespace Meridian.Backtesting.Interop;

/// <summary>
/// Canonical values of <see cref="EngineAssumptionKeys.DayTimeInForceConvention"/> and
/// <see cref="EngineAssumptionKeys.ImmediateOrCancelConvention"/>. Scenario orders are submitted at a
/// bar's close, so "the day" and "immediately" are ambiguous on bars: a day order placed at the close
/// may belong to the session that just ended or the next one, and an immediate order may be judged
/// against the close it was placed at or against the next bar. Each convention names one reading;
/// runs declare theirs, and the reference calculator evaluates any of them.
/// </summary>
public static class TimeInForceConventions
{
    /// <summary>
    /// Day: the order expires at the first session close strictly after it was submitted, so an order
    /// placed at bar N's close works through bar N+1 and no further. QuantConnect LEAN
    /// <c>DayTimeInForce</c> for equities (ported as <see cref="LeanDayTimeInForceRule"/>), Meridian
    /// native next-bar timing (<c>BacktestEngine</c> day-end sweep), and Meridian's NautilusTrader
    /// adapter (which cancels the order itself; see <see cref="DayNotExpiredByVenue"/>) all use it.
    /// </summary>
    public const string DayExpiresAtFirstSessionCloseAfterSubmission = "day-expires-at-first-session-close-after-submission";

    /// <summary>
    /// Day, as NautilusTrader 1.231.0's simulated venue treats a <c>TimeInForce.DAY</c> order on its
    /// own (observed): nothing expires it, so it works like good-til-cancelled. Only orders with an
    /// expire time (GTD) are expired by the venue. Kept so the difference can be quantified; Meridian's
    /// adapter does not run under it.
    /// </summary>
    public const string DayNotExpiredByVenue = "day-not-expired-by-venue-works-as-gtc";

    /// <summary>
    /// Immediate-or-cancel, Meridian native next-bar timing: the order is evaluated on bar N+1 alone,
    /// under the run's limit convention for a working order, and whatever does not fill is cancelled.
    /// It never fills on the submission bar.
    /// </summary>
    public const string IocFirstBarAfterSubmissionThenCancel = "ioc-first-bar-after-submission-then-cancel";

    /// <summary>
    /// Immediate-or-cancel, NautilusTrader 1.231.0 (observed; <c>_process_limit_order</c>): the order
    /// is judged once, at submission, against the submission bar's close. A marketable order fills at
    /// that close; any other is cancelled at once and never reaches a later bar.
    /// </summary>
    public const string IocAtSubmissionCloseThenCancel = "ioc-at-submission-close-then-cancel";

    public static IReadOnlyList<string> Day { get; } = [DayExpiresAtFirstSessionCloseAfterSubmission, DayNotExpiredByVenue];

    public static IReadOnlyList<string> ImmediateOrCancel { get; } = [IocFirstBarAfterSubmissionThenCancel, IocAtSubmissionCloseThenCancel];

    public static bool IsKnownDay(string? convention) => convention is not null && Day.Contains(convention);

    public static bool IsKnownImmediateOrCancel(string? convention) => convention is not null && ImmediateOrCancel.Contains(convention);

    /// <summary>
    /// The last bar index on which a day order submitted at <paramref name="submittedBarIndex"/>'s
    /// close can still fill under <paramref name="convention"/>. A bar's trades happen after the previous
    /// bar's close and up to its own, so bar i is eligible while the previous close is before expiry.
    /// </summary>
    public static int LastEligibleBarForDayOrder(string convention, EngineScenario scenario, int submittedBarIndex)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        if (convention == DayNotExpiredByVenue)
            return scenario.Bars.Count - 1;
        if (convention != DayExpiresAtFirstSessionCloseAfterSubmission)
            throw new ArgumentOutOfRangeException(nameof(convention), convention, "Unknown day time-in-force convention.");

        var closes = scenario.Bars.Select(b => b.CloseTimeUtc).ToList();
        var expiry = LeanDayTimeInForceRule.ExpiresAtUtc(scenario.Instrument.Kind, closes[submittedBarIndex], closes);
        if (expiry is null)
            return scenario.Bars.Count - 1;
        var last = submittedBarIndex;
        for (var i = submittedBarIndex + 1; i < scenario.Bars.Count && closes[i - 1] < expiry.Value; i++)
            last = i;
        return last;
    }
}
