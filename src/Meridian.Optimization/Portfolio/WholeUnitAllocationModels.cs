namespace Meridian.Optimization.Portfolio;

/// <summary>
/// One target position. <see cref="TargetWeight"/> is a fraction of total portfolio value (cash plus
/// current holdings at the supplied prices), not of the cash being invested.
/// </summary>
public sealed record WholeUnitAsset(string AssetId, string Currency, decimal TargetWeight, decimal Price)
{
    /// <summary>Currency value of one unit is price × multiplier (100 for a standard equity option, 0.01 for a per-100 bond price).</summary>
    public decimal Multiplier { get; init; } = 1m;

    /// <summary>Smallest tradable quantity. Trades are whole multiples of it; an existing odd lot stays until sold in full lots.</summary>
    public decimal QuantityIncrement { get; init; } = 1m;

    /// <summary>Units already held. Short positions are not supported.</summary>
    public decimal CurrentQuantity { get; init; }

    /// <summary>Optional limits on the quantity held after trading.</summary>
    public decimal? MinQuantity { get; init; }
    public decimal? MaxQuantity { get; init; }

    /// <summary>Fee per unit traded, in the request currency.</summary>
    public decimal FeePerUnit { get; init; }

    /// <summary>Fee as a fraction of traded value (0.001 is ten basis points).</summary>
    public decimal FeeRate { get; init; }
}

/// <summary>
/// Turns target weights into tradable quantities without spending more than <see cref="AvailableCash"/>.
/// Everything is in <see cref="Currency"/>; other currencies are rejected, never converted. Weights may sum
/// to less than one, in which case the remainder is the cash target. They are never rescaled.
/// </summary>
public sealed record WholeUnitAllocationRequest(string Currency, decimal AvailableCash, IReadOnlyList<WholeUnitAsset> Assets)
{
    /// <summary>Cash that must remain after every purchase and fee.</summary>
    public decimal MinimumCash { get; init; }

    /// <summary>Whether existing holdings may be reduced. Off by default: only purchases are proposed.</summary>
    public bool AllowSales { get; init; }

    /// <summary>Whether unsettled sale proceeds may pay for purchases. Off by default.</summary>
    public bool SaleProceedsFundPurchases { get; init; }

    /// <summary>When the prices were observed, and where. Reported with the result; not used in the calculation.</summary>
    public DateTimeOffset? PricesAsOf { get; init; }
    public string? PriceSource { get; init; }

    /// <summary>Largest shortfall against a conventional method that is treated as a tie, in currency.</summary>
    public decimal MonetaryTolerance { get; init; } = 0.01m;
}

/// <summary>One asset under one method, computed in decimal from the original request.</summary>
public sealed record WholeUnitLine(
    string AssetId,
    decimal CurrentQuantity,
    decimal TradeQuantity,
    decimal FinalQuantity,
    decimal TargetValue,
    decimal FinalValue,
    decimal TargetWeight,
    decimal FinalWeight,
    decimal Fee);

/// <summary>
/// A complete set of quantities. <see cref="TrackingCost"/> is Σ|final − target value| over every asset and cash
/// before fees, plus <see cref="Fees"/>. Fees are added separately because a method with spare cash would
/// otherwise look better for wasting it. <see cref="Breaches"/> is empty only when every requested limit holds exactly.
/// </summary>
public sealed record WholeUnitPlan(
    string Method,
    IReadOnlyList<WholeUnitLine> Lines,
    decimal PurchaseCost,
    decimal SaleProceeds,
    decimal Fees,
    decimal EndingCash,
    decimal TargetCash,
    decimal TrackingCost,
    IReadOnlyList<string> Breaches);

/// <summary>
/// <see cref="Plan"/> is present only when the solver reported an optimum and Meridian's decimal checks accepted it.
/// <see cref="Comparison"/> holds simple rounding methods for any valid request, including when no plan is available.
/// </summary>
public sealed record WholeUnitAllocationResult(
    OptimizationStatus Status,
    OptimizationResult Optimization,
    string Currency,
    decimal PortfolioValue,
    WholeUnitPlan? Plan,
    IReadOnlyList<WholeUnitPlan> Comparison,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyList<string> Assumptions)
{
    public const string CalculationVersion = "whole-unit-allocation-v1";
    public string ModelVersion { get; init; } = CalculationVersion;
    public bool IsUsable => Status == OptimizationStatus.Optimal && Plan is not null;
}
