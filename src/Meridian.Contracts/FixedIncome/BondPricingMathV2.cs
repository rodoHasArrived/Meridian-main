namespace Meridian.Contracts.FixedIncome;

/// <summary>
/// Schedule pricing for new decisions. Keep the unversioned <see cref="BondPricingMath"/>
/// entry points on v1 for retained analytics and settlement receipts. Both versions use
/// the same discount factors, sensitivity formulas, rounding and price residual test.
/// </summary>
public static class BondPricingMathV2
{
    public const string ModelVersion = "bond-pricing-math-v2";

    public static bool TryPrice(
        IReadOnlyList<BondPricingCashFlow> flows,
        decimal annualYield,
        BondYieldConvention convention,
        int paymentsPerYear,
        out BondPriceMeasures? measures,
        out string? refusal)
    {
        measures = null;
        return TryPrepare(flows, convention, paymentsPerYear, out var payments, out refusal)
            && BondPricingMath.TryPrice(payments, annualYield, convention, paymentsPerYear, out measures, out refusal);
    }

    public static bool TrySolveYield(
        IReadOnlyList<BondPricingCashFlow> flows,
        decimal dirtyPrice,
        BondYieldConvention convention,
        int paymentsPerYear,
        out decimal annualYield,
        out string? refusal)
    {
        // V1 can return its last candidate alongside a failed residual check.
        // V2 only publishes a rate after the entire solve succeeds.
        annualYield = 0m;
        if (!TryPrepare(flows, convention, paymentsPerYear, out var payments, out refusal)
            || !BondPricingMath.TrySolveYield(payments, dirtyPrice, convention, paymentsPerYear, out var candidate, out refusal))
            return false;
        annualYield = candidate;
        return true;
    }

    private static bool TryPrepare(IReadOnlyList<BondPricingCashFlow> flows, BondYieldConvention convention,
        int frequency, out IReadOnlyList<BondPricingCashFlow> payments, out string? refusal)
    {
        // Validate before filtering. Zero rows still count against the schedule
        // limit and must have positive times. They never constrain a discount base.
        payments = flows;
        if (!BondPricingMath.Validate(flows, convention, frequency, out refusal))
            return false;
        if (flows.Any(static flow => flow.Amount == 0m))
            payments = flows.Where(static flow => flow.Amount > 0m).ToArray();
        return true;
    }
}
