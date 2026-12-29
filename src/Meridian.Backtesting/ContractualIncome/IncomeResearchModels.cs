using Meridian.Optimization;
using Meridian.Contracts.CashFlows;

namespace Meridian.Backtesting.ContractualIncome;

public enum IncomeAllocationMethod
{
    GreedyV1,
    ScenarioOptimizedV1
}

public enum IncomeObjective
{
    NetCashIncome,
    CarryAndRoll,
    LowerScenarioReturn
}

/// <summary>Amounts are in the discount curve currency. Rates and weights are fractions unless labelled Bps.</summary>
public sealed record IncomeStudy(
    DateOnly AsOf,
    DateTimeOffset KnowledgeCutoff,
    DateOnly Horizon,
    CashFlowCurveSnapshot DiscountCurve,
    decimal Budget,
    int MaxPositions,
    decimal MaxWeight,
    IncomeObjective Objective,
    decimal FundingRate = 0,
    decimal StressRateShiftBps = 0,
    decimal MinimumScore = 0)
{
    public IncomeAllocationMethod AllocationMethod { get; init; } = IncomeAllocationMethod.GreedyV1;

    /// <summary>Inclusive per-unit profit return floor, independent of the strict score hurdle.</summary>
    public decimal? MinimumReturn { get; init; }

    public IReadOnlyList<IncomeStressPath> AdditionalPaths { get; init; } = [];

    /// <summary>Positive cash needs after AsOf through Horizon, in study currency.</summary>
    public IReadOnlyDictionary<DateOnly, decimal>? Withdrawals { get; init; }
}

/// <summary>Overrides keyed by base run ID. Omitted exposures retain their base flows and spread.</summary>
public sealed record IncomeStressPath(string Name, decimal RateShiftBps,
    IReadOnlyDictionary<Guid, IncomePathOverride> Overrides);

public sealed record IncomePathOverride(ContractualCashFlowRun? Run = null, decimal SpreadShiftBps = 0);

/// <summary>
/// One unit buys the entire projected stream for DirtyCost, including accrued interest.
/// An omitted stress run holds contractual flows constant under the discount shock.
/// </summary>
public sealed record IncomeCandidate(
    ContractualCashFlowRun BaseRun,
    decimal DirtyCost,
    DateTimeOffset QuotedAt,
    string QuoteSource,
    int AvailableUnits,
    decimal EntryCostBps = 0,
    decimal SpreadBps = 0,
    decimal StressSpreadShiftBps = 0,
    ContractualCashFlowRun? StressRun = null)
{
    /// <summary>Valuation haircut on the positive residual mark after rate and spread shocks.</summary>
    public decimal ExitCostBps { get; init; }
    public decimal UnitCost => DirtyCost * (1 + EntryCostBps / 10000m);
}

/// <summary>Capitalized interest is a balance change only. It is already in later payments.</summary>
public sealed record IncomeAttribution(
    decimal DirtyCost,
    decimal EntryCost,
    decimal CashInterest,
    decimal CapitalizedInterest,
    decimal ScheduledPrincipal,
    decimal Prepayment,
    decimal Redemption,
    decimal RedemptionPremium,
    decimal PrepaymentPenalty,
    decimal FundingCost,
    decimal RolledValue,
    decimal RateImpact,
    decimal SpreadImpact)
{
    /// <summary>Unavailable when the curve covers remaining tenors only.</summary>
    public decimal? EntryModelValue { get; init; }
    public decimal? EntryEdge => EntryModelValue - DirtyCost - EntryCost;
    public decimal? CarryAndRoll => CashInterest + PrincipalReturned + RedemptionPremium + PrepaymentPenalty
        + RolledValue - EntryModelValue;
    public decimal ExitCost { get; init; }
    public decimal GrossTerminalValue => RolledValue + RateImpact + SpreadImpact;
    public decimal TerminalValue => GrossTerminalValue - ExitCost;
    public decimal PrincipalReturned => ScheduledPrincipal + Prepayment + Redemption;
    public decimal NetCashIncome => CashInterest - FundingCost - EntryCost;
    public decimal Profit => NetCashIncome + PrincipalReturned + RedemptionPremium + PrepaymentPenalty
        + TerminalValue - DirtyCost;
}

public sealed record IncomeDecision(
    IncomeCandidate Candidate,
    decimal Score,
    int Units,
    string Reason,
    IncomeAttribution BasePerUnit,
    IncomeAttribution StressPerUnit,
    ContractualCashFlowRunComparison? LifetimeComparison)
{
    public IReadOnlyDictionary<string, IncomeAttribution> AdditionalPerUnit { get; init; } =
        new Dictionary<string, IncomeAttribution>();

    internal string? Exclusion(IncomeStudy study)
    {
        if (Score <= study.MinimumScore)
            return "BelowHurdle";
        var totalReturn = study.Objective == IncomeObjective.LowerScenarioReturn ? Score : BasePerUnit.Profit / Candidate.UnitCost;
        return totalReturn < study.MinimumReturn ? "BelowReturnFloor" : null;
    }

    public decimal Invested => Units * Candidate.UnitCost;
}

public sealed record IncomePayment(decimal Interest, decimal Principal, decimal RedemptionPremium, decimal PrepaymentPenalty)
{
    public decimal Cash => Interest + Principal + RedemptionPremium + PrepaymentPenalty;
}

public sealed record IncomeScenario(
    IncomeAttribution Totals,
    decimal EndingCash,
    decimal EndingValue,
    decimal Return,
    IReadOnlyDictionary<DateOnly, decimal> GrossReceipts)
{
    public IReadOnlyDictionary<DateOnly, IncomePayment> Payments { get; init; } =
        new Dictionary<DateOnly, IncomePayment>();
}

/// <summary>Objective is in study currency, before external withdrawals.</summary>
public sealed record IncomeOptimizationEvidence(
    SolverIdentity Solver,
    OptimizationStatus Status,
    OptimizationTolerances Tolerances,
    decimal Objective,
    string VerificationScope);

/// <summary>Research evidence only. Rejected candidates remain visible even when no capital is deployed.</summary>
public sealed record IncomeStudyResult(
    IncomeStudy Study,
    IReadOnlyList<IncomeDecision> Decisions,
    decimal Uninvested,
    IncomeScenario Base,
    IncomeScenario Stress)
{
    public IReadOnlyDictionary<string, IncomeScenario> AdditionalScenarios { get; init; } =
        new Dictionary<string, IncomeScenario>();
    public IReadOnlyList<IncomeCoverage> Coverage { get; init; } = [];
    public IncomeOptimizationEvidence? Optimization { get; init; }
    public bool IsPostable => false;
}
