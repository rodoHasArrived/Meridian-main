using Meridian.Contracts.CashFlows;
using Meridian.FSharp.Pricing;

namespace Meridian.Backtesting.EmbeddedOptions;

/// <summary>One dated election with the payments that follow it, as the contract engine calculates them.</summary>
internal sealed record EmbeddedRight(
    string Name,
    bool HeldByInvestor,
    DateOnly Decision,
    DateOnly Settlement,
    ContractualCashFlowEvent[] Events,
    decimal RefinancingCost);

/// <summary>
/// Turns retained exercise and prepayment terms into dated elections. Each one replays the run with
/// that election, so price, accrued interest, penalty and notice stay with the contract engine.
/// </summary>
internal static class EmbeddedRights
{
    internal const string AmericanSampled = "AmericanExerciseSampledMonthly";
    internal const string PrepaymentSampled = "PrepaymentSampledOnPaymentDates";
    internal const string NoticePassed = "EarlierNoticeAssumedNotGiven";

    /// <summary>A reason the economics cannot be represented, or null.</summary>
    internal static string? Unsupported(EmbeddedOptionOffer offer)
    {
        var (run, stream) = (offer.Run, offer.Run.Contract.Streams[0]);
        if (offer.UnmodelledRights.Count > 0)
            return "UnmodelledRights";
        if (run.Request.Exercises is { Count: > 0 } || run.Request.Prepayments is { Count: > 0 })
            return "ExerciseAlreadySelected";
        if (stream.IndexName is not null)
            return "RateDependentCoupon";
        if (run.Contract.Exercises?.Any(e => e.MakeWhole is not null) == true)
            return "RateDependentRedemptionPrice";
        return null;
    }

    internal static EmbeddedRight[] Build(EmbeddedOptionOffer offer, DateOnly asOf, ISet<string> disclosures)
    {
        var run = offer.Run;
        var stream = run.Contract.Streams[0];
        var scheduled = run.Result.Events;
        var payoff = scheduled.First(e => e.ClosingBalance == 0).Date;
        var closed = run.Result.Evidence.Calendars.SelectMany(c => c.NonBusinessDays).ToHashSet();
        var rights = new List<EmbeddedRight>();

        foreach (var window in run.Result.ExerciseEligibility)
        {
            var entry = run.Contract.Exercises!.Single(e => e.Side == window.Side && e.StartDate == window.EntryStartDate);
            var american = window.Style == CashFlowExerciseStyle.American;
            if (american)
                disclosures.Add(AmericanSampled);
            foreach (var date in american ? Monthly(window) : window.Dates)
            {
                if (date <= asOf || date >= payoff)
                    continue;
                var notice = LatestNotice(entry, date);
                if (notice < asOf)
                {
                    disclosures.Add(NoticePassed);
                    continue;
                }
                var amount = Balance(date);
                Add(window.Side.ToString(), window.Side == CashFlowExerciseSide.Put, notice, date, amount, run.Request with
                {
                    Exercises = [new(window.Side, window.EntryStartDate, stream.StreamId, date, notice, amount,
                        SelectedLotAmounts: entry.PartialRedemption == "ByLot" ? [amount] : null)]
                });
            }
        }

        if (stream.PrepaymentAllowed)
        {
            disclosures.Add(PrepaymentSampled);
            foreach (var payment in scheduled.Where(e => e.Date > asOf && e.CashInterest > 0 && e.ClosingBalance > 0))
                Add("Prepayment", false, payment.Date, payment.Date, payment.ClosingBalance, run.Request with
                {
                    Prepayments = [new(stream.StreamId, payment.Date, payment.Date.AddDays(1),
                        CashFlowPrepaymentMethod.Amount, payment.ClosingBalance)]
                });
        }

        // Paying more to the investor than the issuer owes on the same election is contradictory.
        foreach (var same in rights.GroupBy(r => (r.Decision, r.Settlement)))
            if (same.Where(r => r.HeldByInvestor).Select(Total).DefaultIfEmpty(0).Max()
                > same.Where(r => !r.HeldByInvestor).Select(Total).DefaultIfEmpty(decimal.MaxValue).Min())
                throw new ArgumentException($"Put price exceeds call price on {same.Key.Settlement} for {run.SubjectId}.");
        return rights.OrderBy(r => r.Decision).ThenBy(r => r.HeldByInvestor).ThenBy(r => r.Settlement).ToArray();

        void Add(string name, bool investor, DateOnly decision, DateOnly settlement, decimal principal, ContractualCashFlowRequest request)
        {
            var result = ContractualCashFlowEngine.Replay(run with { Request = request });
            if (!result.IsCalculated)
                throw new ArgumentException($"{name} on {settlement} for {run.SubjectId}: {string.Join(", ", result.Blockers.Select(b => b.Code))}");
            rights.Add(new(name, investor, decision, settlement, [.. result.Events.Where(e => e.Date > asOf)],
                investor ? 0 : principal * offer.RefinancingCostBps / 10000m));
        }

        decimal Total(EmbeddedRight right) => right.Events.Where(e => e.Date >= right.Settlement).Sum(e => e.NetCash);

        decimal Balance(DateOnly date) => scheduled.LastOrDefault(e => e.Date <= date)?.ClosingBalance ?? scheduled[0].OpeningBalance;

        IEnumerable<DateOnly> Monthly(CashFlowExerciseEligibility window)
        {
            for (var month = 0; ; month++)
            {
                var date = window.EntryStartDate.AddMonths(month);
                while (closed.Contains(date))
                    date = date.AddDays(1);
                if (date > window.WindowEnd)
                    yield break;
                yield return date;
            }
        }

        DateOnly LatestNotice(ContractualExerciseEntry entry, DateOnly date)
        {
            var remaining = entry.MinimumNoticeDays ?? 0;
            if (entry.NoticeDayType != "Business")
                return date.AddDays(-remaining);
            while (remaining > 0)
            {
                date = date.AddDays(-1);
                // Stop once notice is already past. Retained calendars need not reach further back.
                if (date < asOf)
                    return date;
                if (!closed.Contains(date))
                    remaining--;
            }
            return date;
        }
    }

    internal static DatedCash[] Cash(IEnumerable<ContractualCashFlowEvent> events, DateOnly from, bool inclusive = false) =>
        [.. events.Where(e => (inclusive ? e.Date >= from : e.Date > from) && e.NetCash != 0)
            .Select(e => new DatedCash(e.Date.DayNumber - from.DayNumber, (double)e.NetCash))];
}
