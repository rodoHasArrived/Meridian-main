namespace Meridian.Contracts.Workstation;

/// <summary>
/// Turns target weights into whole tradable quantities within available cash. Computed over these inputs only:
/// nothing is ordered, reserved, posted or retained.
/// </summary>
/// <param name="Currency">Three-letter currency of every amount in the request.</param>
/// <param name="AvailableCash">Settled cash that may be spent.</param>
/// <param name="AssetTable">
/// One header line, then one line per asset, comma-separated. Required columns: <c>asset, weight, price</c>. Optional:
/// <c>held, bid, ask, increment, multiplier, min, max, accrued, fee per unit, fee rate, minimum fee, order fee, purchase tax,
/// gain tax, cost, settles, price time</c>. Weights, fee rates and tax rates are fractions (<c>0.4</c>) or percentages
/// (<c>40%</c>). <c>cost</c> is quoted like <c>price</c>, before the multiplier. An empty optional cell takes its default. Lines starting with <c>#</c> are ignored.
/// </param>
public sealed record WholeUnitAllocationPreviewRequest(string Currency, decimal AvailableCash, string AssetTable)
{
    public decimal MinimumCash { get; init; }
    public bool AllowSales { get; init; }
    public bool SaleProceedsFundPurchases { get; init; }
    public bool AllowShortPositions { get; init; }

    /// <summary>Cash held per unit of short value, for example 1.5. Required with short positions.</summary>
    public decimal? ShortMarginRate { get; init; }

    /// <summary>Largest total of absolute position values, as a fraction of portfolio value. Required with short positions.</summary>
    public decimal? MaximumGrossExposure { get; init; }

    /// <summary>
    /// When the prices were observed, for every asset without its own <c>price time</c>: an ISO 8601 date and time with an offset,
    /// such as <c>2026-12-22T21:00:00Z</c>. Text, so that a missing offset is refused rather than read in the host's time zone.
    /// </summary>
    public string? PricesAsOf { get; init; }
    public string? PriceSource { get; init; }

    /// <summary>Oldest accepted price, measured from the host's clock. Required unless <see cref="AcceptUncheckedPrices"/> is set.</summary>
    public decimal? MaximumPriceAgeHours { get; init; }
    public bool AcceptUncheckedPrices { get; init; }
}

/// <param name="TradeQuantity">Positive to buy, negative to sell, zero to leave alone.</param>
public sealed record WholeUnitAllocationLineDto(string AssetId, decimal CurrentQuantity, decimal TradeQuantity, decimal FinalQuantity,
    decimal TargetValue, decimal FinalValue, decimal TargetWeight, decimal FinalWeight, decimal Fee, decimal SpreadCost, decimal Tax);

/// <param name="TrackingCost">Total gap between final and target value across assets and cash before costs, plus every cost.</param>
/// <param name="Breaches">Limits this method does not meet; empty when it is usable.</param>
public sealed record WholeUnitAllocationPlanDto(string Method, IReadOnlyList<WholeUnitAllocationLineDto> Lines, decimal PurchaseCash, decimal SaleCash,
    decimal Fees, decimal SpreadCost, decimal Taxes, decimal EndingCash, decimal TargetCash, decimal ShortMargin, decimal GrossExposure,
    decimal TrackingCost, IReadOnlyList<string> Breaches);

/// <param name="Status">
/// <c>Optimal</c>, <c>Infeasible</c>, <c>InvalidProblem</c>, <c>SolverUnavailable</c>, <c>SolverFailed</c>, <c>VerificationFailed</c>,
/// <c>Unbounded</c> or <c>Cancelled</c>. Only <c>Optimal</c> carries a plan.
/// </param>
/// <param name="EvaluatedAt">Host time that price age was measured from.</param>
/// <param name="Comparison">Simple rounding methods for the same request, whether or not a plan is available.</param>
public sealed record WholeUnitAllocationPreviewResult(string Status, bool IsUsable, string Currency, decimal PortfolioValue, DateTimeOffset EvaluatedAt,
    WholeUnitAllocationPlanDto? Plan, IReadOnlyList<WholeUnitAllocationPlanDto> Comparison, IReadOnlyList<string> Diagnostics,
    IReadOnlyList<string> Assumptions, string ModelVersion, string? Solver);
