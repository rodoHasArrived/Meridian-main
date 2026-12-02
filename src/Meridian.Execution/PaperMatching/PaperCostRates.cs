namespace Meridian.Execution.PaperMatching;

/// <summary>
/// The paper cost rates in effect when a session was created: the resolved
/// <see cref="PaperTradingCostOptions"/> values that <see cref="PaperTradingCostModel"/> charges.
/// <see cref="PaperTradingCostModel.CostModelVersion"/> names the formula; these name its inputs, so a
/// session's costs stay explainable after the host's configuration changes. Commission kind is the
/// <see cref="PaperCommissionKind"/> name so the retained JSON is stable.
/// </summary>
public sealed record PaperCostRates(
    string CommissionKind,
    decimal CommissionRate,
    decimal CommissionMinimum,
    decimal? CommissionMaximum,
    decimal FeePerOrder,
    decimal FeeBasisPoints,
    decimal SlippageBasisPoints)
{
    /// <summary>Captures <paramref name="options"/>, or the defaults the cost model applies when none are configured.</summary>
    public static PaperCostRates From(PaperTradingCostOptions? options)
    {
        var resolved = options ?? new PaperTradingCostOptions();
        return new PaperCostRates(
            resolved.CommissionKind.ToString(),
            resolved.CommissionRate,
            resolved.CommissionMinimum,
            resolved.CommissionMaximum,
            resolved.FeePerOrder,
            resolved.FeeBasisPoints,
            resolved.SlippageBasisPoints);
    }
}
