using System.Reflection;
using Meridian.Contracts.FixedIncome;
using QLNet;

namespace Meridian.Instruments.FixedIncome.Verification;

/// <summary>
/// Independent re-derivation of <see cref="BondPricingMath"/> measures with QLNet (BSD-3-Clause,
/// a C# port of QuantLib). Discount factors come from QLNet's <c>InterestRate</c> compounding
/// rules, the yield is re-solved with QLNet's <c>Brent</c> root finder, and duration and
/// convexity are taken by five-point central finite differences of the QLNet price rather than Meridian's
/// closed-form sensitivities, so neither the arithmetic nor the numerical method is shared.
/// </summary>
/// <remarks>
/// The check runs on Meridian's own year fractions; schedules, day counts and accrued interest
/// are out of scope. QLNet uses binary floating point throughout; tolerances below are stated per
/// measure and are deliberately looser than Meridian's twelve-decimal rounding.
/// Provenance: docs/reference/third-party-components.md.
/// </remarks>
public sealed class QlNetBondPricingCheck : IBondPricingIndependentCheck
{
    public const string EngineName = "QLNet";
    public const string MethodDescription =
        "QLNet InterestRate discounting; QLNet Brent yield solve (accuracy 1e-13); five-point central finite differences (h=1e-4 duration, h=1e-3 convexity).";

    // Per-measure tolerances. Prices are per 100 face; yields are annual fractions; durations in years.
    internal const decimal PriceTolerance = 0.000001m;          // 1e-6 per 100 face
    internal const decimal YieldTolerance = 0.0000000001m;      // 1e-10 (0.000001 bp)
    internal const decimal DurationTolerance = 0.000001m;       // 1e-6 years
    internal const decimal ConvexityRelativeTolerance = 0.00001m; // 1e-5 of convexity
    internal const decimal Dv01Tolerance = 0.00000001m;         // 1e-8 per 100 face

    private static readonly Lazy<string?> s_engineVersion = new(ResolveEngineVersion);

    public static string? EngineVersion => s_engineVersion.Value;

    public BondPricingIndependentCheckResult Check(BondPricingIndependentCheckInput input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        return Reprice(input, input.MeridianMeasures.DirtyPrice, ct);
    }

    internal static BondPricingIndependentCheckResult Reprice(BondPricingIndependentCheckInput input,
        decimal yieldTargetDirty, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return BondPricingIndependentCheckResult.Unavailable(EngineName, EngineVersion, "The independent check was cancelled.");
        if (!TryMapConvention(input.Convention, input.PaymentsPerYear, out var compounding, out var frequency, out var reason)
            || !TryValidateFlows(input.Flows, out reason))
            return NotComparable(reason!);

        try
        {
            var flows = input.Flows.Select(static f => ((double)f.Amount, (double)f.TimeInYears)).ToArray();
            var y = (double)input.AnnualYield;
            if (!TryPrice(flows, y, compounding, frequency, out var price) || price <= 0d)
                return NotComparable("QLNet cannot discount these cash flows at the reported yield.");

            var macaulay = flows.Sum(f => f.Item1 * f.Item2 * Discount(y, f.Item2, compounding, frequency)) / price;
            // Five-point (fourth-order) stencils keep truncation error below the stated tolerances
            // even for 40-year, monthly-pay flows; shorter steps would trade it for rounding error.
            const double hd = 1e-4, hc = 1e-3;
            if (!TryStencil(flows, y, hd, compounding, frequency, out var d) || !TryStencil(flows, y, hc, compounding, frequency, out var c))
                return NotComparable("The reported yield is too close to the compounding boundary for finite-difference sensitivities.");
            var modified = (8d * (d.Down1 - d.Up1) - (d.Down2 - d.Up2)) / (12d * hd * price);
            var convexity = (-c.Up2 + 16d * c.Up1 - 30d * price + 16d * c.Down1 - c.Down2) / (12d * hc * hc * price);
            var dv01 = modified * price * 0.0001d;

            ct.ThrowIfCancellationRequested();
            var solvedYield = SolveYield(flows, (double)yieldTargetDirty, y, compounding, frequency);

            var meridian = input.MeridianMeasures;
            var convexityTolerance = Math.Max(0.000001m, Math.Abs(meridian.Convexity) * ConvexityRelativeTolerance);
            IReadOnlyList<BondPricingMeasureComparison> comparisons =
            [
                Compare("DirtyPrice", meridian.DirtyPrice, price, PriceTolerance),
                Compare("YieldFromDirtyPrice", input.AnnualYield, solvedYield, YieldTolerance),
                Compare("MacaulayDuration", meridian.MacaulayDuration, macaulay, DurationTolerance),
                Compare("ModifiedDuration", meridian.ModifiedDuration, modified, DurationTolerance),
                Compare("Convexity", meridian.Convexity, convexity, convexityTolerance),
                Compare("Dv01", meridian.Dv01, dv01, Dv01Tolerance)
            ];
            var status = comparisons.All(static c => c.WithinTolerance)
                ? BondPricingIndependentCheckStatus.Agreed
                : BondPricingIndependentCheckStatus.Diverged;
            var why = status == BondPricingIndependentCheckStatus.Diverged
                ? "Measures outside tolerance: " + string.Join(", ", comparisons.Where(static c => !c.WithinTolerance).Select(static c => c.Measure)) + "."
                : null;
            return new(status, EngineName, EngineVersion, BondPricingMath.ModelVersion, MethodDescription, comparisons, why);
        }
        catch (OperationCanceledException)
        {
            return BondPricingIndependentCheckResult.Unavailable(EngineName, EngineVersion, "The independent check was cancelled.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // QLNet reports precondition failures and non-bracketed solves through QL_REQUIRE/QL_FAIL
            // exceptions; an engine refusal must never fail or alter the Meridian calculation.
            return NotComparable("QLNet refused the inputs: " + ex.Message);
        }
    }

    /// <summary>QLNet's dirty price of dated cash per 100 face at one yield; false when it cannot be discounted.</summary>
    internal static bool TryDirtyPrice(IReadOnlyList<BondPricingCashFlow> flows, BondYieldConvention convention, int paymentsPerYear,
        decimal yield, out double price)
    {
        price = 0d;
        return TryMapConvention(convention, paymentsPerYear, out var compounding, out var frequency, out _)
            && TryPrice(flows.Select(static f => ((double)f.Amount, (double)f.TimeInYears)).ToArray(), (double)yield,
                compounding, frequency, out price);
    }

    private static BondPricingIndependentCheckResult NotComparable(string reason)
        => new(BondPricingIndependentCheckStatus.NotComparable, EngineName, EngineVersion, BondPricingMath.ModelVersion,
            MethodDescription, [], reason);

    private static bool TryMapConvention(BondYieldConvention convention, int paymentsPerYear,
        out Compounding compounding, out Frequency frequency, out string? reason)
    {
        reason = null;
        compounding = Compounding.Compounded;
        frequency = Frequency.Annual;
        switch (convention)
        {
            case BondYieldConvention.Simple:
                compounding = Compounding.Simple;
                return true;
            case BondYieldConvention.AnnualEffective:
                return true;
            case BondYieldConvention.NominalPeriodic:
                frequency = paymentsPerYear switch
                {
                    1 => Frequency.Annual,
                    2 => Frequency.Semiannual,
                    3 => Frequency.EveryFourthMonth,
                    4 => Frequency.Quarterly,
                    6 => Frequency.Bimonthly,
                    12 => Frequency.Monthly,
                    _ => Frequency.OtherFrequency
                };
                if (frequency == Frequency.OtherFrequency)
                {
                    reason = $"QLNet has no compounding frequency for {paymentsPerYear} periods per year.";
                    return false;
                }
                return true;
            default:
                reason = "The yield convention has no QLNet equivalent.";
                return false;
        }
    }

    private static bool TryValidateFlows(IReadOnlyList<BondPricingCashFlow>? flows, out string? reason)
    {
        reason = flows is null || flows.Count == 0 || flows.Any(static f => f is null || f.Amount < 0m || f.TimeInYears <= 0m)
                 || !flows.Any(static f => f.Amount > 0m)
            ? "The check requires nonnegative future cash flows at positive year fractions."
            : null;
        return reason is null;
    }

    private static double Discount(double yield, double time, Compounding compounding, Frequency frequency)
        => new InterestRate(yield, new Actual365Fixed(), compounding, frequency).discountFactor(time);

    private static bool TryPrice((double Amount, double Time)[] flows, double yield, Compounding compounding,
        Frequency frequency, out double price)
    {
        price = 0d;
        var periods = compounding == Compounding.Simple ? 1d : (double)(int)frequency;
        foreach (var (amount, time) in flows)
        {
            var basis = compounding == Compounding.Simple ? 1d + yield * time : 1d + yield / periods;
            if (basis <= 0d)
                return false;
            price += amount * Discount(yield, time, compounding, frequency);
        }
        return double.IsFinite(price);
    }

    private readonly record struct Stencil(double Up1, double Up2, double Down1, double Down2);

    private static bool TryStencil((double Amount, double Time)[] flows, double y, double h, Compounding compounding,
        Frequency frequency, out Stencil stencil)
    {
        stencil = default;
        if (!TryPrice(flows, y + h, compounding, frequency, out var up1) || !TryPrice(flows, y + 2d * h, compounding, frequency, out var up2)
            || !TryPrice(flows, y - h, compounding, frequency, out var down1) || !TryPrice(flows, y - 2d * h, compounding, frequency, out var down2))
            return false;
        stencil = new(up1, up2, down1, down2);
        return true;
    }

    private static decimal SolveYield((double Amount, double Time)[] flows, double dirtyPrice, double guess,
        Compounding compounding, Frequency frequency)
    {
        var periods = compounding == Compounding.Simple ? 1d : (double)(int)frequency;
        var lower = compounding == Compounding.Simple
            ? -1d / flows.Max(static f => f.Time)
            : -periods;
        lower += Math.Max(Math.Abs(lower) * 1e-9d, 1e-12d);
        var solver = new Brent();
        solver.setMaxEvaluations(1000);
        return (decimal)solver.solve(new PriceObjective(flows, dirtyPrice, compounding, frequency), 1e-13, guess,
            lower, Math.Max(1d, guess * 2d + 1d));
    }

    private sealed class PriceObjective((double Amount, double Time)[] flows, double target,
        Compounding compounding, Frequency frequency) : ISolver1d
    {
        public override double value(double v)
            => TryPrice(flows, v, compounding, frequency, out var price) ? price - target : double.MaxValue;
    }

    private static BondPricingMeasureComparison Compare(string measure, decimal meridian, double independent, decimal tolerance)
    {
        if (!double.IsFinite(independent) || Math.Abs(independent) > (double)decimal.MaxValue / 2d)
            return new(measure, meridian, 0m, decimal.MaxValue, tolerance, false);
        var value = decimal.Round((decimal)independent, 12, MidpointRounding.AwayFromZero);
        return Compare(measure, meridian, value, tolerance);
    }

    private static BondPricingMeasureComparison Compare(string measure, decimal meridian, decimal independent, decimal tolerance)
    {
        var difference = Math.Abs(meridian - independent);
        return new(measure, meridian, independent, difference, tolerance, difference <= tolerance);
    }

    private static string? ResolveEngineVersion()
    {
        var assembly = typeof(InterestRate).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
               ?? assembly.GetName().Version?.ToString();
    }
}
