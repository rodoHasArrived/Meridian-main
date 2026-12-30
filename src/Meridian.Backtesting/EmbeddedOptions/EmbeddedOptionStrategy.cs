using Meridian.Backtesting.ContractualIncome;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.EmbeddedOptions;

/// <summary>
/// Ranks fixed-rate debt by what is left after valuing the redemption rights inside it, then holds one
/// long-only portfolio, with optional financing and rate hedge, across every supplied rate path.
/// Invalid evidence fails the study. Unsupported economics stay visible and receive no capital.
/// </summary>
public static class EmbeddedOptionStrategy
{
    public static EmbeddedOptionStudyResult Evaluate(EmbeddedOptionStudy study, IReadOnlyList<EmbeddedOptionOffer> universe)
    {
        ArgumentNullException.ThrowIfNull(study);
        ArgumentNullException.ThrowIfNull(universe);
        Validate(study, universe);

        EmbeddedOptionPosition? hedge = null;
        if (study.Hedge is { } terms)
        {
            var disclosures = new HashSet<string>();
            if (Refusal(study, terms.Instrument) is { } reason)
                throw new ArgumentException($"Hedge instrument: {reason}.");
            hedge = EmbeddedOptionPosition.Create(study, terms.Instrument, disclosures)
                ?? throw new ArgumentException("No spread explains the hedge instrument's price.");
            if (hedge.ExerciseDates > 0 || disclosures.Count > 0)
                throw new ArgumentException("The hedge instrument must not carry redemption rights.");
        }

        var ranked = universe.Select(offer => Assess(study, offer, hedge))
            .OrderByDescending(d => d.Score ?? decimal.MinValue)
            .ThenBy(d => d.Offer.Run.SubjectId)
            .ThenBy(d => d.Offer.Run.SubjectKind, StringComparer.Ordinal)
            .ToArray();

        var (equity, positions, decisions) = (study.Equity, 0, new List<EmbeddedOptionDecision>());
        foreach (var decision in ranked)
        {
            if (decision.Score is not { } score)
            {
                decisions.Add(decision);
                continue;
            }
            var perUnit = UnitEquity(study, decision.Offer);
            var units = (int)Math.Min(decision.Offer.AvailableUnits,
                decimal.Floor(Math.Min(equity, study.Equity * study.MaxWeight) / perUnit));
            var reason = score <= study.MinimumScore ? "BelowHurdle"
                : positions >= study.MaxPositions ? "PositionLimit"
                : decision.Offer.AvailableUnits == 0 ? "NoLiquidity"
                : units == 0 ? "InsufficientAllocation" : "Selected";
            if (reason == "Selected")
            {
                equity -= units * perUnit;
                positions++;
            }
            else
                units = 0;
            decisions.Add(decision with { Units = units, Reason = reason });
        }

        var held = decisions.Where(d => d.Units > 0).ToArray();
        return new(study, decisions, equity,
            held.Sum(d => d.Units * d.Offer.DirtyCost) * (study.Financing?.AdvanceRate ?? 0),
            study.Paths.ToDictionary(p => p.Name, p => Aggregate(study, p, held, equity)))
        {
            NetRateSensitivityPerBp = held.Sum(d => -d.Units * (d.Offer.DirtyCost * d.Analytics!.OptionAdjustedDuration / 10000m
                - d.Analytics.HedgeRatio * (decimal)(hedge?.PerBp ?? 0)))
        };
    }

    private static EmbeddedOptionDecision Assess(EmbeddedOptionStudy study, EmbeddedOptionOffer offer, EmbeddedOptionPosition? hedge)
    {
        var disclosures = new SortedSet<string>(StringComparer.Ordinal);
        EmbeddedOptionDecision Refuse(string reason) => new(offer, 0, reason, null, null,
            new Dictionary<string, EmbeddedOptionPathResult>(), [.. disclosures]);

        if (Refusal(study, offer) is { } unsupported)
            return Refuse($"Unsupported:{unsupported}");
        if (EmbeddedOptionPosition.Create(study, offer, disclosures) is not { } position)
            return Refuse("NoSpreadExplainsPrice");

        var ratio = hedge is null ? 0 : (study.Hedge!.Mode == EmbeddedOptionHedgeMode.OptionAdjusted
            ? position.PerBp : position.PerBpToMaturity) / hedge.PerBp;
        var paths = study.Paths.ToDictionary(p => p.Name, p => position.Simulate(p, hedge, ratio));
        decimal Bps(double spread) => (decimal)(spread * 10000);
        decimal Years(double perBp) => (decimal)perBp * 10000m / offer.DirtyCost;
        var analytics = new EmbeddedOptionAnalytics(Bps(position.StaticSpread), position.SpreadToWorst is { } worst ? Bps(worst) : null, Bps(position.Spread),
            (decimal)position.OptionFreeValue, Years(position.PerBpToMaturity), Years(position.PerBp), (decimal)ratio, position.ExerciseDates);
        decimal? score = study.Objective switch
        {
            EmbeddedOptionObjective.SpreadToMaturity => analytics.SpreadToMaturityBps,
            EmbeddedOptionObjective.SpreadToWorst => analytics.SpreadToWorstBps,
            EmbeddedOptionObjective.OptionAdjustedSpread => analytics.OptionAdjustedSpreadBps,
            _ => paths.Values.Min(p => p.PerUnit.Profit) / UnitEquity(study, offer)
        };
        return new(offer, 0, score is null ? "NoSpreadToWorst" : "Unallocated", score, analytics, paths, [.. disclosures]);
    }

    private static EmbeddedOptionScenario Aggregate(EmbeddedOptionStudy study, RatePath path, EmbeddedOptionDecision[] held, decimal uninvested)
    {
        decimal Sum(Func<EmbeddedOptionOutcome, decimal> amount) => held.Sum(d => d.Units * amount(d.Paths[path.Name].PerUnit));
        var totals = new EmbeddedOptionOutcome(Sum(o => o.DirtyCost), Sum(o => o.EntryCost), Sum(o => o.CashInterest),
            Sum(o => o.PrincipalReturned), Sum(o => o.RedemptionPremium), Sum(o => o.ReinvestmentIncome), Sum(o => o.TerminalMark),
            Sum(o => o.ExitCost), Sum(o => o.FundingCost), Sum(o => o.HedgeProfit), Sum(o => o.TermsIgnoredProfit));
        var income = uninvested * (decimal)(new RatePathMarket(study, path).Growth(study.AsOf) - 1);
        var profit = totals.Profit + income;
        return new(totals, income, study.Equity + profit, profit / study.Equity,
            held.Count(d => d.Paths[path.Name].Exercise is not null));
    }

    private static decimal UnitEquity(EmbeddedOptionStudy study, EmbeddedOptionOffer offer) =>
        offer.DirtyCost * (1 - (study.Financing?.AdvanceRate ?? 0)) + offer.EntryCost;

    private static string? Refusal(EmbeddedOptionStudy study, EmbeddedOptionOffer offer)
    {
        if (EmbeddedRights.Unsupported(offer) is { } reason)
            return reason;
        var last = offer.Run.Result.Events[^1].Date;
        return SecurityCurveRules.DiscountFactorAt(study.DiscountCurve.Version, study.AsOf, last) is null
            ? "DiscountCurveCoverage" : null;
    }

    private static void Validate(EmbeddedOptionStudy study, IReadOnlyList<EmbeddedOptionOffer> universe)
    {
        // Identity, cutoff, curve and replay checks are the same as for the contractual income study.
        var evidence = new IncomeStudy(study.AsOf, study.KnowledgeCutoff, study.Horizon, study.DiscountCurve,
            study.Equity, study.MaxPositions, study.MaxWeight, IncomeObjective.CarryAndRoll);
        var offers = study.Hedge is { } hedge ? universe.Append(hedge.Instrument).ToArray() : universe;
        if (universe.Count == 0 || offers.Any(o => o is null || o.UnmodelledRights is null
            || o.UnmodelledRights.Any(string.IsNullOrWhiteSpace)))
            throw new ArgumentException("Require a universe whose offers each state any rights the packet does not carry.");
        var candidates = offers.Select(o => new IncomeCandidate(o.Run, o.DirtyCost, o.QuotedAt, o.QuoteSource,
            o.AvailableUnits, o.EntryCostBps)
        { ExitCostBps = o.ExitCostBps }).ToArray();
        IncomeEvidence.Validate(evidence, candidates);
        foreach (var candidate in candidates)
            IncomeEvidence.ValidateCandidate(evidence, candidate);

        if (!Enum.IsDefined(study.Objective) || offers.Any(o => o.RefinancingCostBps < 0))
            throw new ArgumentException("Unknown objective or negative refinancing cost.");
        if (study.Volatility is not { NormalVolatilityBps: > 0, MeanReversion: >= 0, MaxStepDays: >= 1 and <= 92 }
            || string.IsNullOrWhiteSpace(study.Volatility.Source))
            throw new ArgumentException("Require a sourced positive volatility, nonnegative mean reversion and steps of 1 to 92 days.");
        if (study.Paths is not { Count: > 0 } || study.Paths.Any(p => p is null || string.IsNullOrWhiteSpace(p.Name) || p.Points is null)
            || study.Paths.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != study.Paths.Count
            || study.Paths.Any(p => p.Points.Select(x => x.Date).Prepend(study.AsOf).Zip(p.Points.Select(x => x.Date)).Any(x => x.Second <= x.First)))
            throw new ArgumentException("Require distinctly named paths whose points follow the study date in order.");
        if (study.Financing is { } f && (f.AdvanceRate is < 0 or >= 1 || f.AnnualRate < 0))
            throw new ArgumentException("Require an advance rate in [0, 1) and a nonnegative funding rate.");
        if (study.Hedge is { } h && (!Enum.IsDefined(h.Mode) || h.BorrowCostBps < 0))
            throw new ArgumentException("Unknown hedge mode or negative borrow cost.");
        if (SecurityCurveRules.DiscountFactorAt(study.DiscountCurve.Version, study.AsOf, study.Horizon) is null)
            throw new ArgumentException("Discount curve does not cover the horizon.");
    }
}
