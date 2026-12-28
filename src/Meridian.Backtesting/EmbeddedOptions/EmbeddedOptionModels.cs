using Meridian.Contracts.CashFlows;

namespace Meridian.Backtesting.EmbeddedOptions;

public enum EmbeddedOptionObjective
{
    /// <summary>Spread to the scheduled payments, as if no right is ever exercised.</summary>
    SpreadToMaturity,
    /// <summary>Lowest static spread across maturity and every issuer or borrower redemption.</summary>
    SpreadToWorst,
    /// <summary>Spread left after valuing every right on the rate lattice.</summary>
    OptionAdjustedSpread,
    /// <summary>Lowest profit on equity across the supplied paths, including financing and hedge.</summary>
    LowestPathReturn
}

public enum EmbeddedOptionHedgeMode
{
    /// <summary>Match rate sensitivity as if every scheduled payment arrives.</summary>
    ToMaturity,
    /// <summary>Match the sensitivity of the position including its rights.</summary>
    OptionAdjusted
}

/// <summary>Annual normal volatility of the short rate. An assumption, not calibrated to option quotes.</summary>
public sealed record RateVolatilityAssumption(decimal NormalVolatilityBps, decimal MeanReversion, string Source, int MaxStepDays = 30);

/// <summary>Cumulative change from today's curve and spreads on this date.</summary>
public sealed record RatePathPoint(DateOnly Date, decimal RateShiftBps, decimal SpreadShiftBps = 0);

/// <summary>Changes start at zero on the study date, move linearly between points, then hold.</summary>
public sealed record RatePath(string Name, IReadOnlyList<RatePathPoint> Points);

/// <summary>Fixed-rate borrowing against dirty cost, repaid at the horizon even after an early redemption.</summary>
public sealed record TermFinancing(decimal AdvanceRate, decimal AnnualRate);

/// <summary>
/// Short an option-free instrument, sized at entry and closed on the decision date of any exercise,
/// otherwise at the horizon. It moves with the rate path but not the spread path.
/// </summary>
public sealed record EmbeddedOptionHedge(EmbeddedOptionOffer Instrument, EmbeddedOptionHedgeMode Mode, decimal BorrowCostBps = 0);

/// <summary>Amounts are in the discount curve currency. Rates and weights are fractions unless labelled Bps.</summary>
public sealed record EmbeddedOptionStudy(
    DateOnly AsOf,
    DateTimeOffset KnowledgeCutoff,
    DateOnly Horizon,
    CashFlowCurveSnapshot DiscountCurve,
    decimal Equity,
    int MaxPositions,
    decimal MaxWeight,
    EmbeddedOptionObjective Objective,
    RateVolatilityAssumption Volatility,
    IReadOnlyList<RatePath> Paths)
{
    /// <summary>Strict hurdle: basis points for spread objectives, a fraction of equity for returns.</summary>
    public decimal MinimumScore { get; init; }
    public TermFinancing? Financing { get; init; }
    public EmbeddedOptionHedge? Hedge { get; init; }
}

/// <summary>
/// One unit buys the entire projected stream for <paramref name="DirtyCost"/>. Leave exercises and
/// prepayments out of the run: the study decides them. <paramref name="UnmodelledRights"/> must name
/// every right the packet does not carry, such as conversion. An empty list states there are none.
/// </summary>
public sealed record EmbeddedOptionOffer(
    ContractualCashFlowRun Run,
    decimal DirtyCost,
    DateTimeOffset QuotedAt,
    string QuoteSource,
    int AvailableUnits,
    IReadOnlyList<string> UnmodelledRights)
{
    public decimal EntryCostBps { get; init; }
    public decimal ExitCostBps { get; init; }

    /// <summary>
    /// Refinancing cost, in basis points of principal, that must be covered before the issuer or
    /// borrower redeems. The investor never receives it.
    /// </summary>
    public decimal RefinancingCostBps { get; init; }

    public decimal EntryCost => DirtyCost * EntryCostBps / 10000m;
}

/// <summary>
/// Per-unit analytics at the study date. Durations are effective, in years. Spread to worst is null when
/// the price is too far above an imminent redemption for any spread to explain it.
/// </summary>
public sealed record EmbeddedOptionAnalytics(
    decimal SpreadToMaturityBps,
    decimal? SpreadToWorstBps,
    decimal OptionAdjustedSpreadBps,
    decimal OptionFreeValue,
    decimal DurationToMaturity,
    decimal OptionAdjustedDuration,
    decimal HedgeRatio,
    int ExerciseDates)
{
    /// <summary>Spread that only pays for the rights: positive when the issuer's rights dominate.</summary>
    public decimal OptionCostBps => SpreadToMaturityBps - OptionAdjustedSpreadBps;
}

/// <summary>The election a path produced, with both sides of the comparison that caused it.</summary>
public sealed record EmbeddedOptionExercise(
    string Right,
    DateOnly DecisionDate,
    DateOnly SettlementDate,
    decimal ContinuationValue,
    decimal SettlementValue,
    decimal RefinancingCost);

/// <summary>Horizon-date money for one unit, or for a whole portfolio.</summary>
public sealed record EmbeddedOptionOutcome(
    decimal DirtyCost,
    decimal EntryCost,
    decimal CashInterest,
    decimal PrincipalReturned,
    decimal RedemptionPremium,
    decimal ReinvestmentIncome,
    decimal TerminalMark,
    decimal ExitCost,
    decimal FundingCost,
    decimal HedgeProfit,
    decimal TermsIgnoredProfit)
{
    public decimal UnhedgedProfit => CashInterest + PrincipalReturned + RedemptionPremium + ReinvestmentIncome
        + TerminalMark - ExitCost - FundingCost - EntryCost - DirtyCost;
    public decimal Profit => UnhedgedProfit + HedgeProfit;

    /// <summary>
    /// Unhedged profit less that of an analyst who prices the same purchase as if its rights did not exist.
    /// </summary>
    public decimal ContractTermEffect => UnhedgedProfit - TermsIgnoredProfit;
}

public sealed record EmbeddedOptionPathResult(EmbeddedOptionOutcome PerUnit, EmbeddedOptionExercise? Exercise);

/// <summary>Analytics are absent when the economics are unsupported or no spread explains the price.</summary>
public sealed record EmbeddedOptionDecision(
    EmbeddedOptionOffer Offer,
    int Units,
    string Reason,
    decimal? Score,
    EmbeddedOptionAnalytics? Analytics,
    IReadOnlyDictionary<string, EmbeddedOptionPathResult> Paths,
    IReadOnlyList<string> Disclosures);

public sealed record EmbeddedOptionScenario(
    EmbeddedOptionOutcome Totals,
    decimal UninvestedIncome,
    decimal EndingEquity,
    decimal Return,
    int PositionsExercised);

/// <summary>Research evidence only. Every offer stays visible with the reason it was held or refused.</summary>
public sealed record EmbeddedOptionStudyResult(
    EmbeddedOptionStudy Study,
    IReadOnlyList<EmbeddedOptionDecision> Decisions,
    decimal UninvestedEquity,
    decimal Borrowed,
    IReadOnlyDictionary<string, EmbeddedOptionScenario> Scenarios)
{
    /// <summary>Change in value for a one basis point rise in rates at entry, net of the hedge.</summary>
    public decimal NetRateSensitivityPerBp { get; init; }
    public bool IsPostable => false;
}
