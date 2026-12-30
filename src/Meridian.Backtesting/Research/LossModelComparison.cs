using Meridian.FSharp.Risk;

namespace Meridian.Backtesting.Research;

/// <summary>Caller-declared provenance. A sample cannot establish its own independence.</summary>
public sealed record LossSampleRun(string RunId, string Rng, int Seed, string Partition, int Count, string Unit,
    string Horizon, string Direction, string Design, bool IndependentInputs);

public sealed record LossMetricCheck(string Metric, int UnitPower, double Expected, double? Observed,
    double? SignedError, double Lower, double Upper, string Status);

public sealed record LossComparison(AnalyticalLossModel Model, LossSampleRun Run, string ToleranceVersion,
    string Estimator, int Observations, IReadOnlyList<LossMetricCheck> Checks, string Status, string Reason);

/// <summary>Limited to the calibrated synthetic laws. No trading, pricing or model certification authority.</summary>
public static class LossModelComparison
{
    private const string Version = "iid-rank-398-of-399/1";
    private const string Estimator = "Empirical population (N), streaming central moments/1";

    /// <summary>Arithmetic comparison for finite laws only. There is no sampling allowance.</summary>
    public static IReadOnlyList<LossMetricCheck> CompareExact(DistributionSummary reference, DistributionSummary observed)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(observed);
        if (reference.Unit != observed.Unit || reference.Horizon != observed.Horizon || reference.Order != 4 || observed.Order != 4)
            throw new ArgumentException("Require fourth-order summaries with identical units and horizons.");

        static LossMetricCheck Exact(string name, DistributionMetric expected, DistributionMetric actual)
        {
            double x = expected.Value ?? throw new ArgumentException("The reference quantity is unavailable.");
            return Check(name, expected.UnitPower, x, actual.Value, 1e-12 + 1e-12 * Math.Abs(x));
        }
        return
        [
            Exact("Mean", reference.Cumulants[0], observed.Cumulants[0]),
            Exact("Variance", reference.Cumulants[1], observed.Cumulants[1]),
            Exact("Skewness", reference.Skewness, observed.Skewness),
            Exact("Excess kurtosis", reference.ExcessKurtosis, observed.ExcessKurtosis)
        ];
    }

    public static LossComparison Compare(AnalyticalLossModel model, LossSampleRun run, IEnumerable<double> losses,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(losses);
        ct.ThrowIfCancellationRequested();

        int seen = 0;
        LossComparison Stop(string status, string reason) => new(model, run, Version, Estimator, seen, [], status, reason);
        if (run.Count < 0 || string.IsNullOrWhiteSpace(run.RunId) || string.IsNullOrWhiteSpace(run.Partition)
            || string.IsNullOrWhiteSpace(run.Rng))
            return Stop("InvalidInput", "Missing run identity or invalid count.");
        if (run.Unit != model.Unit || run.Horizon != model.Horizon || run.Direction != model.Direction)
            return Stop("InvalidInput", "Units, horizon and loss direction must match the benchmark.");
        if (run.Design != "IID" || !run.IndependentInputs)
            return Stop("UnsupportedDesign", "Requires independent inputs and unweighted IID draws.");
        if (model.Calibration is null)
            return Stop("UnsupportedModel", "No sampling budget for these parameters.");
        if (Budget.For(model.Calibration, run.Count) is not { } budget)
            return Stop("InsufficientEvidence", "No calibration at this sample size.");

        // Pébay's singleton merge. Each update uses the previous second and third central sums.
        // Express scaled counts in their natural units until reporting, to avoid money powers.
        double mean = 0, m2 = 0, m3 = 0, m4 = 0;
        bool offSupport = false, varied = false;
        foreach (var loss in losses)
        {
            ct.ThrowIfCancellationRequested();
            if (++seen > run.Count || !double.IsFinite(loss))
                return Stop("InvalidInput", "Extra draw or nonfinite loss.");
            double x = loss / model.Scale;
            offSupport |= model.Calibration switch
            {
                "binomial" => x is < 0 or > 100 || x != Math.Truncate(x) || x * model.Scale != loss,
                "compound" => x < 0 || x != Math.Truncate(x),
                _ => false
            };
            double n = seen, delta = x - mean, step = delta / n;
            varied |= seen > 1 && delta != 0;
            double term = delta * step * (n - 1);
            m4 += term * step * step * (n * n - 3 * n + 3) + 6 * step * step * m2 - 4 * step * m3;
            m3 += term * step * (n - 2) - 3 * step * m2;
            m2 += term;
            mean += step;
        }
        ct.ThrowIfCancellationRequested();
        if (seen < run.Count)
            return Stop("InsufficientEvidence", "Stream ended before the declared count.");
        if (!double.IsFinite(m4) || !double.IsFinite(m3) || !double.IsFinite(m2) || m2 < 0 || !double.IsFinite(mean))
            return Stop("InvalidInput", "Stream outside numerical range.");

        double v = m2 / seen;
        // A subnormal fourth average can lose precision, even with a normal sum.
        // If it rounds to zero the reported excess would be an impossible -3.
        if (varied && (v == 0 || m4 <= 0 || !double.IsNormal(m4 / seen)))
            return Stop("InvalidInput", "Nonconstant stream lost dispersion in accumulation.");
        var theory = model.Theory;
        double variance = theory.Cumulants[1].Value!.Value;
        double varianceCenter = variance * (seen - 1) / seen;
        LossMetricCheck[] checks =
        [
            Check("Mean", 1, theory.Cumulants[0].Value!.Value, mean * model.Scale,
                budget.Mean * Math.Sqrt(variance / seen)),
            Check("Variance", 2, varianceCenter, v * model.Scale * model.Scale,
                budget.Variance * model.Scale * model.Scale),
            Check("Skewness", 0, theory.Skewness.Value!.Value, v > 0 ? m3 / seen / v / Math.Sqrt(v) : null, budget.Skew),
            Check("Excess kurtosis", 0, theory.ExcessKurtosis.Value!.Value, v > 0 ? m4 / seen / v / v - 3 : null, budget.Excess)
        ];
        var (status, reason) = !budget.Eligible ? ("Inconclusive", "Holdout alarm rate exceeded the calibration criterion.")
            : offSupport ? ("Discrepancy", "Draws outside the declared support.")
            : checks.Any(c => c.Status == "Discrepancy") ? ("Discrepancy", "At least one mandatory quantity is outside its bounds.")
            : checks.Any(c => c.Status != "WithinBounds") ? ("InsufficientEvidence", "A mandatory quantity is unavailable.")
            : ("WithinBounds", "Agreement is limited to these four statistics under the declared assumptions.");
        return new(model, run, Version, Estimator, seen, checks, status, reason);
    }

    // Endpoints are inclusive. Compare on the reported scale so the displayed endpoints are attainable.
    internal static LossMetricCheck Check(string name, int power, double expected, double? observed, double radius)
    {
        double lower = expected - radius, upper = expected + radius;
        if (radius < 0 || !double.IsFinite(lower) || !double.IsFinite(upper))
            throw new ArithmeticException("Comparison interval outside numeric range.");
        if (observed is not { } x || !double.IsFinite(x) || !double.IsFinite(x - expected))
            return new(name, power, expected, null, null, lower, upper, "Unavailable");
        return new(name, power, expected, x, x - expected, lower, upper,
            x >= lower && x <= upper ? "WithinBounds" : "Discrepancy");
    }

    // One-based rank 398 of 399 independent reference replicates, per metric. See LossCalibration.
    // Mean in standard errors, variance in unscaled units squared. Holdout is disjoint.
    private sealed record Budget(double Mean, double Variance, double Skew, double Excess, bool Eligible)
    {
        internal static Budget? For(string family, int count) => (family, count) switch
        {
            ("normal", 10_000) => new(2.8606692859547422, 0.16805015620232355, 0.06152968200776225, 0.12069538205742214, false),
            ("normal", 100_000) => new(2.687298759947915, 0.05748746110843905, 0.022025425590553267, 0.04405560791200269, true),
            ("normal", 1_000_000) => new(3.19162785550553, 0.013643640682137192, 0.006734380945700893, 0.01459760470146687, true),
            ("binomial", 10_000) => new(2.742857142857158, 0.08828758999990738, 0.07887291196834922, 0.2758836498342501, true),
            ("binomial", 100_000) => new(2.8212034268216724, 0.02806805910034038, 0.02393261106495892, 0.09818413029791123, true),
            ("binomial", 1_000_000) => new(2.918571428571453, 0.008935869081903913, 0.008431188730800288, 0.03399430242396734, true),
            ("compound", 10_000) => new(2.5677694600567222, 0.4969030399998662, 0.09370414335802235, 0.44664443511840746, true),
            ("compound", 100_000) => new(2.8710000000000235, 0.1589481635977279, 0.03837099417026002, 0.16984006531489226, true),
            ("compound", 1_000_000) => new(2.816324484145984, 0.05201065742112476, 0.010555186625174628, 0.04761150777539547, true),
            _ => null
        };
    }
}
