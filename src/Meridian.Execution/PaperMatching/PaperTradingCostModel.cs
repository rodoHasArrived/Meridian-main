using Meridian.FSharp.Trading;

namespace Meridian.Execution.PaperMatching;

/// <summary>
/// Cost breakdown for one paper fill. <see cref="Commission"/>, <see cref="Fees"/>, and
/// <see cref="SlippageCost"/> are explicit cash costs charged to the paper account;
/// <see cref="SpreadCost"/> is the implicit cost already embedded in the fill price
/// (distance from the quote midpoint), reported for economics visibility.
/// </summary>
public sealed record PaperFillCostBreakdown(
    decimal Commission,
    decimal Fees,
    decimal SlippageCost,
    decimal SpreadCost,
    string CostModelVersion)
{
    /// <summary>Total explicit cash cost charged to the account for this fill.</summary>
    public decimal ExplicitCost => Commission + Fees + SlippageCost;

    /// <summary>A zero-cost breakdown (used when no cost model is configured).</summary>
    public static PaperFillCostBreakdown Zero { get; } =
        new(0m, 0m, 0m, 0m, PaperTradingCostModel.CostModelVersion);
}

/// <summary>
/// Computes commission, fee, slippage, and spread costs for paper fills from
/// <see cref="PaperTradingCostOptions"/>. This is the documented cost policy
/// (<see cref="CostModelVersion"/>) used by the paper gateway and recorded on paper
/// sessions for promotion evidence.
/// </summary>
public sealed class PaperTradingCostModel
{
    /// <summary>
    /// Version identifier for this cost policy, recorded on paper sessions and cited by
    /// promotion evidence.
    /// </summary>
    public const string CostModelVersion = "paper-cost/1";

    private readonly PaperTradingCostOptions _options;

    /// <summary>Creates a cost model over the given options (defaults when omitted).</summary>
    public PaperTradingCostModel(PaperTradingCostOptions? options = null)
    {
        _options = options ?? new PaperTradingCostOptions();
    }

    /// <summary>
    /// Computes the cost breakdown for one fill.
    /// </summary>
    /// <param name="quantity">Fill quantity (sign ignored).</param>
    /// <param name="fillPrice">Fill price.</param>
    /// <param name="midPrice">
    /// Observed quote midpoint in effect at fill time, when quotes were available; used to
    /// report the implicit spread cost.
    /// </param>
    /// <param name="contractMultiplier">
    /// Value of one unit of <paramref name="quantity"/> per unit of <paramref name="fillPrice"/>
    /// (100 for a standard equity option; 0.01 for face value quoted as a percentage of par, so
    /// 100,000 face at 101.25 is a 101,250 principal). Notional-based charges (basis-point commission, fees,
    /// slippage) and the spread cost use the multiplied principal the paper book moves; per-share
    /// and fixed per-order charges do not depend on it.
    /// </param>
    public PaperFillCostBreakdown Compute(
        decimal quantity,
        decimal fillPrice,
        decimal? midPrice,
        decimal contractMultiplier = 1m)
    {
        if (quantity == 0m || fillPrice <= 0m)
            return PaperFillCostBreakdown.Zero;

        var rate = _options.CommissionKind switch
        {
            PaperCommissionKind.PerShare => CommissionRate.NewPerUnit(_options.CommissionRate),
            PaperCommissionKind.BasisPointsOfNotional => CommissionRate.NewBasisPoints(_options.CommissionRate),
            PaperCommissionKind.FixedPerOrder => CommissionRate.NewFixed(_options.CommissionRate),
            _ => CommissionRate.NewFixed(0m)
        };
        var charges = TransactionCosts.Paper(quantity, fillPrice, midPrice, contractMultiplier,
            rate, _options.CommissionMinimum, _options.CommissionMaximum,
            _options.FeePerOrder, _options.FeeBasisPoints, _options.SlippageBasisPoints);
        return new PaperFillCostBreakdown(charges.Commission, charges.Fees,
            charges.SlippageCost, charges.SpreadCost, CostModelVersion);
    }
}
