namespace Meridian.Optimization.Portfolio;

/// <summary>
/// One target position. <see cref="TargetWeight"/> is a fraction of total portfolio value (cash plus current
/// holdings at the supplied prices), not of the cash being invested. A negative weight is a short target.
/// All per-unit amounts are in the request currency.
/// </summary>
public sealed record WholeUnitAsset(string AssetId, string Currency, decimal TargetWeight, decimal Price)
{
    /// <summary>Currency value of one unit is price × multiplier (100 for a standard equity option, 0.01 for a per-100 bond price).</summary>
    public decimal Multiplier { get; init; } = 1m;

    /// <summary>Smallest tradable quantity. Trades are whole multiples of it; an existing odd lot stays until traded in full lots.</summary>
    public decimal QuantityIncrement { get; init; } = 1m;

    /// <summary>Units already held; negative when short.</summary>
    public decimal CurrentQuantity { get; init; }

    /// <summary>Optional limits on the quantity held after trading.</summary>
    public decimal? MinQuantity { get; init; }
    public decimal? MaxQuantity { get; init; }

    /// <summary>Prices trades execute at, in the unit of <see cref="Price"/>, which values the position. Omitted sides trade at <see cref="Price"/>.</summary>
    public decimal? Bid { get; init; }
    public decimal? Ask { get; init; }

    /// <summary>Accrued interest per unit. It is paid on purchase, received on sale and included in position value.</summary>
    public decimal AccruedInterestPerUnit { get; init; }

    /// <summary>Fee per unit traded, and as a fraction of traded value (0.001 is ten basis points).</summary>
    public decimal FeePerUnit { get; init; }
    public decimal FeeRate { get; init; }

    /// <summary>Smallest total of the two proportional fees above on an order, and a flat charge added to every order.</summary>
    public decimal MinimumFee { get; init; }
    public decimal FeePerOrder { get; init; }

    /// <summary>Transaction tax on purchases as a fraction of traded value (stamp duty, for example).</summary>
    public decimal PurchaseTaxRate { get; init; }

    /// <summary>
    /// Tax on realized gains as a fraction, with the average cost it applies to. The cost is quoted like <see cref="Price"/>, before the
    /// multiplier and without accrued interest, so gain is (sale price − cost) × multiplier. Losses earn no credit. Lot choice,
    /// holding periods and wash sales belong to <see cref="LotRelief.LotReliefOptimizer"/>.
    /// </summary>
    public decimal GainTaxRate { get; init; }
    public decimal? CostPrice { get; init; }

    /// <summary>The date a trade agreed now would settle. Give it for every asset or for none.</summary>
    public DateOnly? SettlesOn { get; init; }

    /// <summary>When this price was observed; <see cref="WholeUnitAllocationRequest.PricesAsOf"/> applies when omitted.</summary>
    public DateTimeOffset? PriceAsOf { get; init; }
}

/// <summary>
/// Turns target weights into tradable quantities without spending more than <see cref="AvailableCash"/> (settled cash).
/// Everything is in <see cref="Currency"/>; other currencies are rejected, never converted. Weights may sum to less
/// than one, in which case the remainder is the cash target. They are never rescaled.
/// </summary>
public sealed record WholeUnitAllocationRequest(string Currency, decimal AvailableCash, IReadOnlyList<WholeUnitAsset> Assets)
{
    /// <summary>Cash that must remain after every purchase and cost.</summary>
    public decimal MinimumCash { get; init; }

    /// <summary>Whether existing holdings may be reduced. Off by default: only purchases are proposed.</summary>
    public bool AllowSales { get; init; }

    /// <summary>
    /// Whether sale proceeds may pay for purchases. Off by default. With settlement dates, only proceeds that settle on or
    /// before a purchase settles can fund it; without them, every trade is assumed to settle together.
    /// Proceeds of a short sale never fund a purchase, because they are held as margin.
    /// </summary>
    public bool SaleProceedsFundPurchases { get; init; }

    /// <summary>Whether short positions may be opened or kept. Requires both limits below and <see cref="AllowSales"/>.</summary>
    public bool AllowShortPositions { get; init; }

    /// <summary>
    /// Cash to hold per unit of short market value, including the sale proceeds (1.5 is 150%). At least 1, so proceeds are never spent.
    /// It applies on every settlement date given. An account already below it may not fall further, and must meet it once everything settles.
    /// </summary>
    public decimal? ShortMarginRate { get; init; }

    /// <summary>Largest sum of absolute position values as a fraction of portfolio value.</summary>
    public decimal? MaximumGrossExposure { get; init; }

    /// <summary>When the prices were observed, and where.</summary>
    public DateTimeOffset? PricesAsOf { get; init; }
    public string? PriceSource { get; init; }

    /// <summary>The time price age is measured from, and the oldest price accepted. Both are required unless unchecked prices are accepted.</summary>
    public DateTimeOffset? EvaluatedAt { get; init; }
    public TimeSpan? MaximumPriceAge { get; init; }
    public bool AcceptUncheckedPrices { get; init; }

    /// <summary>Largest shortfall against a conventional method that is treated as a tie, in currency.</summary>
    public decimal MonetaryTolerance { get; init; } = 0.01m;
}

/// <summary>One asset under one method, computed in decimal from the original request. Values include accrued interest.</summary>
public sealed record WholeUnitLine(
    string AssetId,
    decimal CurrentQuantity,
    decimal TradeQuantity,
    decimal FinalQuantity,
    decimal TargetValue,
    decimal FinalValue,
    decimal TargetWeight,
    decimal FinalWeight,
    decimal Fee,
    decimal SpreadCost,
    decimal Tax);

/// <summary>
/// A complete set of quantities. <see cref="TrackingCost"/> is Σ|final − target value| over every asset and cash
/// before costs, plus fees, spread and tax. Costs are added separately because a method with spare cash would
/// otherwise look better for wasting it. <see cref="Breaches"/> is empty only when every requested limit holds exactly.
/// </summary>
public sealed record WholeUnitPlan(
    string Method,
    IReadOnlyList<WholeUnitLine> Lines,
    decimal PurchaseCash,
    decimal SaleCash,
    decimal Fees,
    decimal SpreadCost,
    decimal Taxes,
    decimal EndingCash,
    decimal TargetCash,
    decimal ShortMargin,
    decimal GrossExposure,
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
