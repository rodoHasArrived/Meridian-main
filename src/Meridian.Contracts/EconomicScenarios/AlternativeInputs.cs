namespace Meridian.Contracts.EconomicScenarios;

/// <summary>All inputs are hypothetical USD estimates. Permission must be explicitly sourced.</summary>
public sealed record ResponseTerms(string Action, bool? Permitted, string? Authority, decimal CashPosted,
    decimal SecuritiesPosted, decimal Haircut, decimal AnnualOpportunityRate, decimal HandlingFee,
    int ResolutionDays, DateTimeOffset DeliverableAt, decimal? RequiredCoverage);

public sealed record DisputeCase(EconomicCase Snapshot, string Source, decimal BorrowLimit,
    decimal EligibleInventory, ResponseTerms[] Responses);

/// <summary>Simultaneous indivisible lots. Cash and margin are distinct resources until release at exit.</summary>
public sealed record TradeIntent(string Strategy, int Priority, int StartDay, int ExitDay,
    decimal Cash, decimal Margin, decimal GrossProfit, decimal ExecutionCost);

public sealed record FundingWorld(string Name, decimal Cash, decimal MarginLimit, decimal BorrowLimit,
    decimal AnnualRate, decimal MarginMultiplier);

public sealed record AllocationCase(string Candidate, TradeIntent[] Trades, FundingWorld[] Worlds);

/// <summary>Amounts are absolute USD. Equal 90-day periods, quarterly rates, cash paid at period end.</summary>
public sealed record AmendmentCase(decimal Principal, decimal Cash, decimal CashFloor, decimal[] OtherNetFlows,
    decimal QuarterlyCoupon, decimal[] CashFractions, int[] PikPeriods, decimal[] UpfrontFees);

public sealed record RedemptionPlan(string Name, bool? Permitted, string? Authority, decimal CashUsed,
    decimal LiquidSales, decimal IlliquidSales, decimal Borrowed, decimal ExecutionCost,
    decimal FinancingCost, decimal DepartingCostShare);

public sealed record RedemptionCase(decimal Cash, decimal LiquidAssets, decimal IlliquidAssets,
    decimal BorrowLimit, decimal Request, decimal[] RemainingOwnership, RedemptionPlan[] Plans);
