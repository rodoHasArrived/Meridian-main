using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;
using Meridian.FSharp.Pricing;

namespace Meridian.Backtesting.EmbeddedOptions;

/// <summary>Today's curve held fixed by remaining tenor, plus the path's shift on each date.</summary>
internal sealed class RatePathMarket(EmbeddedOptionStudy study, RatePath? path)
{
    internal double Rate(DateOnly date) => Shift(date, p => p.RateShiftBps);
    internal double Spread(DateOnly date) => Shift(date, p => p.SpreadShiftBps);

    internal double Discount(DateOnly date, int days, double bumpBps = 0)
    {
        var factor = SecurityCurveRules.DiscountFactorAt(study.DiscountCurve.Version, study.AsOf, study.AsOf.AddDays(days))
            ?? throw new ArgumentException($"Discount curve does not cover {days} days.");
        return (double)factor * Math.Exp(-(Rate(date) + bumpBps / 10000) * days / 365);
    }

    /// <summary>Value at the horizon of one unit of cash received on a date and lent until then.</summary>
    internal double Growth(DateOnly date) => 1 / Discount(date, study.Horizon.DayNumber - date.DayNumber);

    private double Shift(DateOnly date, Func<RatePathPoint, decimal> select)
    {
        var (from, value) = (study.AsOf, 0m);
        foreach (var point in path?.Points ?? [])
        {
            if (date <= point.Date)
                return (double)(value + (select(point) - value) * (date.DayNumber - from.DayNumber)
                    / (point.Date.DayNumber - from.DayNumber)) / 10000;
            (from, value) = (point.Date, select(point));
        }
        return (double)value / 10000;
    }
}

/// <summary>One priced unit: its scheduled payments, its rights and the spread that explains its cost.</summary>
internal sealed class EmbeddedOptionPosition
{
    private readonly EmbeddedOptionStudy _study;
    private readonly ContractualCashFlowEvent[] _scheduled;
    private readonly EmbeddedRight[] _rights;
    private readonly double _spread;
    private readonly double _staticSpread;

    private EmbeddedOptionPosition(EmbeddedOptionStudy study, EmbeddedOptionOffer offer, ContractualCashFlowEvent[] scheduled,
        EmbeddedRight[] rights, double spread, double staticSpread, double? worst)
    {
        (_study, Offer, _scheduled, _rights, _spread, _staticSpread, SpreadToWorst) =
            (study, offer, scheduled, rights, spread, staticSpread, worst);
        var today = new RatePathMarket(study, null);
        double Slope(EmbeddedRight[] held, double at) =>
            (Value(today, study.AsOf, held, at, -25) - Value(today, study.AsOf, held, at, 25)) / 50;
        PerBp = Slope(rights, spread);
        PerBpToMaturity = Slope([], staticSpread);
        OptionFreeValue = Value(today, study.AsOf, [], spread);
    }

    internal EmbeddedOptionOffer Offer { get; }
    internal double Spread => _spread;
    internal double StaticSpread => _staticSpread;
    internal double? SpreadToWorst { get; }
    internal double OptionFreeValue { get; }
    /// <summary>Value lost per basis point rise in rates, with and without the rights.</summary>
    internal double PerBp { get; }
    internal double PerBpToMaturity { get; }
    internal int ExerciseDates => _rights.Length;

    /// <summary>Null when no spread within the lattice's search range explains the price.</summary>
    internal static EmbeddedOptionPosition? Create(EmbeddedOptionStudy study, EmbeddedOptionOffer offer, ISet<string> disclosures)
    {
        var scheduled = offer.Run.Result.Events.Where(e => e.Date > study.AsOf).ToArray();
        var rights = EmbeddedRights.Build(offer, study.AsOf, disclosures);
        var market = new RatePathMarket(study, null);
        var lattice = Lattice(study, market, study.AsOf, scheduled, rights);
        var cash = EmbeddedRights.Cash(scheduled, study.AsOf);
        var price = (double)offer.DirtyCost;

        var fixedSpread = lattice.SolveSpread(cash, [], price).Spread;
        var adjusted = rights.Length == 0 ? fixedSpread
            : lattice.SolveSpread(cash, Terms(rights, study.AsOf), price).Spread;
        if (fixedSpread is null || adjusted is null)
            return null;
        // Paying far above an imminent redemption has no meaningful spread to that date.
        double? worst = fixedSpread;
        foreach (var right in rights.Where(r => !r.HeldByInvestor))
        {
            var solved = lattice.SolveSpread(EmbeddedRights.Cash(right.Events, study.AsOf), [], price);
            if (solved.Status == SpreadStatus.PriceTooHigh)
                worst = null;
            else if (solved.Spread < worst)
                worst = solved.Spread;
        }
        return new(study, offer, scheduled, rights, adjusted.Value, fixedSpread.Value, worst);
    }

    internal EmbeddedOptionPathResult Simulate(RatePath path, EmbeddedOptionPosition? hedge, double hedgeRatio)
    {
        var market = new RatePathMarket(_study, path);
        var exercise = Decide(market, out var taken);
        var actual = Hold(market, taken?.Events ?? _scheduled, taken is null ? _rights : [], _spread);
        var ignored = Hold(market, _scheduled, [], _staticSpread);
        var hedgeProfit = hedge is null ? 0 : (decimal)hedgeRatio * hedge.Short(market, exercise?.DecisionDate ?? _study.Horizon);
        return new(actual with { HedgeProfit = hedgeProfit, TermsIgnoredProfit = ignored.UnhedgedProfit }, exercise);
    }

    /// <summary>The first election whose owner prefers it to continuing on this path.</summary>
    private EmbeddedOptionExercise? Decide(RatePathMarket market, out EmbeddedRight? taken)
    {
        foreach (var right in _rights.Where(r => r.Decision <= _study.Horizon))
        {
            var date = right.Decision;
            var spread = _spread + market.Spread(date);
            var later = _rights.Where(r => r.Decision > date).ToArray();
            var continuing = Value(market, date, later, spread) + DueOn(_scheduled, date);
            var settling = Lattice(_study, market, date, right.Events, [])
                .Value(EmbeddedRights.Cash(right.Events, date), [], spread) + DueOn(right.Events, date);
            if (right.HeldByInvestor ? settling <= continuing : continuing - settling <= (double)right.RefinancingCost)
                continue;
            taken = right;
            return new(right.Name, date, right.Settlement, (decimal)continuing, (decimal)settling, right.RefinancingCost);
        }
        taken = null;
        return null;

        // Payments on the study date itself belong to the seller.
        double DueOn(ContractualCashFlowEvent[] events, DateOnly date) =>
            date == _study.AsOf ? 0 : (double)events.Where(e => e.Date == date).Sum(e => e.NetCash);
    }

    private EmbeddedOptionOutcome Hold(RatePathMarket market, ContractualCashFlowEvent[] events, EmbeddedRight[] rights, double spread)
    {
        var horizon = _study.Horizon;
        var received = events.Where(e => e.Date <= horizon).ToArray();
        var mark = (decimal)Value(market, horizon, events, [.. rights.Where(r => r.Decision > horizon)], spread + market.Spread(horizon));
        var funding = _study.Financing is { } f
            ? Offer.DirtyCost * f.AdvanceRate * f.AnnualRate * (horizon.DayNumber - _study.AsOf.DayNumber) / 365 : 0;
        return new(Offer.DirtyCost, Offer.EntryCost, received.Sum(e => e.CashInterest),
            received.Sum(e => e.ScheduledPrincipal + e.ForecastPrepayment + e.RedeemedPrincipal),
            received.Sum(e => e.RedemptionPremium + e.PrepaymentPenalty),
            received.Sum(e => e.NetCash * (decimal)(market.Growth(e.Date) - 1)),
            mark, mark * Offer.ExitCostBps / 10000m, funding, 0, 0);
    }

    /// <summary>Horizon-date profit from shorting one unit now and buying it back on a date.</summary>
    private decimal Short(RatePathMarket market, DateOnly closing)
    {
        var growth = (decimal)market.Growth(_study.AsOf);
        var proceeds = (Offer.DirtyCost - Offer.EntryCost) * growth;
        var paid = _scheduled.Where(e => e.Date <= closing).Sum(e => e.NetCash * (decimal)market.Growth(e.Date));
        var buyback = (decimal)Value(market, closing, _scheduled, [], _spread) * (1 + Offer.ExitCostBps / 10000m)
            * (decimal)market.Growth(closing);
        var borrow = Offer.DirtyCost * _study.Hedge!.BorrowCostBps / 10000m * (closing.DayNumber - _study.AsOf.DayNumber) / 365;
        return proceeds - paid - buyback - borrow;
    }

    private double Value(RatePathMarket market, DateOnly date, EmbeddedRight[] rights, double spread, double bumpBps = 0) =>
        Value(market, date, _scheduled, rights, spread, bumpBps);

    private double Value(RatePathMarket market, DateOnly date, ContractualCashFlowEvent[] events, EmbeddedRight[] rights,
        double spread, double bumpBps = 0)
    {
        var cash = EmbeddedRights.Cash(events, date);
        return cash.Length == 0 ? 0
            : Lattice(_study, market, date, events, rights, bumpBps).Value(cash, Terms(rights, date), spread);
    }

    private static RateLattice Lattice(EmbeddedOptionStudy study, RatePathMarket market, DateOnly date,
        ContractualCashFlowEvent[] events, EmbeddedRight[] rights, double bumpBps = 0)
    {
        var days = events.Concat(rights.SelectMany(r => r.Events)).Select(e => e.Date)
            .Concat(rights.Select(r => r.Decision)).Where(d => d > date).Select(d => d.DayNumber - date.DayNumber)
            // A settlement on the decision date leaves nothing to discount but still needs a lattice.
            .Append(1);
        return new(new((double)study.Volatility.NormalVolatilityBps / 10000, (double)study.Volatility.MeanReversion),
            days, study.Volatility.MaxStepDays, day => market.Discount(date, day, bumpBps));
    }

    private static ExerciseRight[] Terms(EmbeddedRight[] rights, DateOnly date) =>
        [.. rights.Select(r =>
        {
            var decision = r.Decision.DayNumber - date.DayNumber;
            var settlement = EmbeddedRights.Cash(r.Events, r.Decision > date ? r.Decision : date, r.Decision > date)
                .Select(c => new DatedCash(c.Day + decision, c.Amount)).ToArray();
            return new ExerciseRight(r.HeldByInvestor, decision, settlement, (double)r.RefinancingCost);
        })];
}
