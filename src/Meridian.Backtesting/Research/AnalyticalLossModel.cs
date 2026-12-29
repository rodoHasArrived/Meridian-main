using Meridian.FSharp.Risk;

namespace Meridian.Backtesting.Research;

/// <summary>One-year, positive-loss benchmarks. Only the named fixtures have sampling budgets.</summary>
public sealed class AnalyticalLossModel
{
    private AnalyticalLossModel(string family, string parameters, string support, string assumptions,
        string unit, double[] cumulants, string? calibration = null, double scale = 1)
    {
        Family = family;
        Parameters = parameters;
        Support = support;
        Assumptions = assumptions;
        Unit = unit;
        _cumulants = cumulants;
        Calibration = calibration;
        Scale = scale;
        _ = Theory; // Refuse inconsistent or nonfinite theoretical inputs at construction.
    }

    private readonly double[] _cumulants;
    public string Version => "analytical-loss/1";
    public string Family { get; }
    public string Parameters { get; }
    public string Unit { get; }
    public string Horizon => "one year";
    public string Direction => "positive loss";
    public string Support { get; }
    public string Assumptions { get; }
    public DistributionSummary Theory => Distribution.FromCumulants(4, _cumulants, Unit, Horizon);
    internal string? Calibration { get; }
    internal double Scale { get; }

    public static AnalyticalLossModel Normal(double mean, double standardDeviation)
    {
        NonNegative(standardDeviation);
        var variance = standardDeviation * standardDeviation;
        if (standardDeviation > 0 && variance == 0)
            throw new ArgumentOutOfRangeException(nameof(standardDeviation));
        return new("Normal", FormattableString.Invariant($"mean={mean:R}, sd={standardDeviation:R}"),
            standardDeviation == 0 ? "constant" : "real", "Gaussian loss", "USD",
            [mean, variance, 0, 0], mean == 5 && standardDeviation == 2 ? "normal" : null);
    }

    public static AnalyticalLossModel Bernoulli(double probability) => Trials(1, probability, "Bernoulli");

    public static AnalyticalLossModel Binomial(int count, double probability) => Trials(count, probability, "Binomial");

    private static AnalyticalLossModel Trials(int count, double probability, string family)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (!(probability is >= 0 and <= 1))
            throw new ArgumentOutOfRangeException(nameof(probability));
        double mean = count * probability, pq = probability * (1 - probability), variance = mean * (1 - probability);
        return new(family, FormattableString.Invariant($"n={count}, p={probability:R}"),
            FormattableString.Invariant($"integers 0..{count}"), "independent trials with common probability", "count",
            [mean, variance, variance * (1 - 2 * probability), variance * (1 - 6 * pq)],
            count == 100 && probability == 0.02 ? "binomial" : null);
    }

    public static AnalyticalLossModel Poisson(double rate)
    {
        NonNegative(rate);
        return new("Poisson", FormattableString.Invariant($"rate={rate:R}"), "nonnegative integers",
            "constant rate, independent increments", "count", [rate, rate, rate, rate]);
    }

    public static AnalyticalLossModel CompoundPoisson(double rate, double[] severities, double[] masses)
    {
        NonNegative(rate);
        ArgumentNullException.ThrowIfNull(severities);
        ArgumentNullException.ThrowIfNull(masses);
        if (severities.Length is < 1 or > 16 || severities.Any(x => x < 0))
            throw new ArgumentException("Expected 1 to 16 nonnegative severity atoms.", nameof(severities));
        var law = Distribution.DescribeWeighted(severities, masses, "USD", "event");
        var cumulants = law.Raw.Select(m =>
        {
            double moment = m.Value ?? throw new ArithmeticException("Severity outside numeric range.");
            double product = rate * moment;
            if (!double.IsFinite(product) || (rate > 0 && moment > 0 && product == 0))
                throw new ArithmeticException("Compound cumulant outside numeric range.");
            return product;
        }).ToArray();
        var atoms = string.Join(", ", severities.Zip(masses, (x, w) => FormattableString.Invariant($"{x:R}@{w:R}")));
        return new("Compound Poisson", FormattableString.Invariant($"rate={rate:R}, severity@mass={atoms}"),
            "nonnegative sums of severity atoms", "IID severities independent of Poisson count", "USD", cumulants,
            rate == 2 && severities is [1, 3] && masses[0] == masses[1] ? "compound" : null);
    }

    /// <summary>Fixed synthetic credit example. Exposure and LGD remain decimal until statistical scaling.</summary>
    public static AnalyticalLossModel Credit()
    {
        const decimal exposure = 100_000m, lgd = 0.60m;
        const double scale = (double)(exposure * lgd);
        var counts = Binomial(100, 0.02);
        var money = Distribution.AffineTransform(counts.Theory, scale, 0);
        return new("Credit", "n=100, p=0.02, exposure=100000 USD, LGD=0.60", "0..6000000 USD in steps of 60000",
            "independent borrowers, fixed loss per default", "USD", money.Cumulants.Select(x => x.Value!.Value).ToArray(),
            "binomial", scale);
    }

    private static void NonNegative(double value)
    {
        if (!double.IsFinite(value) || value < 0)
            throw new ArgumentOutOfRangeException(nameof(value));
    }
}
