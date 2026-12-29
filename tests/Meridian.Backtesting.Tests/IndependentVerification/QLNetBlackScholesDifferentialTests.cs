using FluentAssertions;
using QLNet;
using BlackScholesCalculator = Meridian.Backtesting.Sdk.Strategies.OptionsOverwrite.BlackScholesCalculator;

namespace Meridian.Backtesting.Tests.IndependentVerification;

/// <summary>
/// Differential conformance of <see cref="BlackScholesCalculator"/> against QLNet 1.13.2
/// <c>BlackCalculator</c> and <c>CumulativeNormalDistribution</c>. Meridian's normal CDF is the
/// Abramowitz and Stegun 26.2.17 approximation (documented maximum error 7.5e-8), so every price
/// tolerance is that error budget propagated through <c>S N(d1) - K e^{-rT} N(d2)</c>; the tests
/// also measure the budget so a silent change of approximation is visible.
/// </summary>
public sealed class QLNetBlackScholesDifferentialTests
{
    private const int Seed = 20261207;
    private const double NcdfErrorBudget = 7.5e-8;

    [Fact]
    public void Normal_cdf_error_is_within_the_documented_Abramowitz_Stegun_budget()
    {
        var exact = new CumulativeNormalDistribution();
        var maxError = 0d;
        for (var x = -8d; x <= 8d; x += 0.001)
            maxError = Math.Max(maxError, Math.Abs(BlackScholesCalculator.Ncdf(x) - exact.value(x)));

        maxError.Should().BeLessThanOrEqualTo(NcdfErrorBudget);
        // The approximation is real: if this ever reads as exact, the implementation changed and the
        // tolerances below should be tightened rather than silently kept.
        maxError.Should().BeGreaterThan(1e-9);
    }

    [Fact]
    public void Call_price_delta_and_vega_agree_with_QLNet_within_the_propagated_budget()
    {
        var rng = new Random(Seed);
        var failures = new List<string>();
        for (var i = 0; i < 2000; i++)
        {
            var (s, k, r, sigma, t) = Inputs(rng);
            var discount = Math.Exp(-r * t);
            var reference = new BlackCalculator(Option.Type.Call, k, s / discount, sigma * Math.Sqrt(t), discount);
            var priceBudget = NcdfErrorBudget * (s + k * discount) + 1e-12;
            var label = $"seed={Seed} #{i} S={s:R} K={k:R} r={r:R} vol={sigma:R} T={t:R}";

            var price = BlackScholesCalculator.CallPrice(s, k, r, sigma, t);
            if (Math.Abs(price - reference.value()) > priceBudget)
                failures.Add($"{label}: price Meridian={price:R} QLNet={reference.value():R}");
            var delta = BlackScholesCalculator.CallDelta(s, k, r, sigma, t);
            if (Math.Abs(delta - reference.delta(s)) > NcdfErrorBudget + 1e-12)
                failures.Add($"{label}: delta Meridian={delta:R} QLNet={reference.delta(s):R}");
            var vega = BlackScholesCalculator.CallVega(s, k, r, sigma, t);
            if (Math.Abs(vega - reference.vega(t)) > Math.Max(1e-12, Math.Abs(vega) * 1e-10))
                failures.Add($"{label}: vega Meridian={vega:R} QLNet={reference.vega(t):R}");
        }

        failures.Should().BeEmpty();
    }

    [Fact]
    public void Implied_volatility_recovers_the_volatility_of_a_QLNet_price()
    {
        var rng = new Random(Seed + 1);
        var failures = new List<string>();
        var compared = 0;
        for (var i = 0; i < 1000; i++)
        {
            var (s, k, r, sigma, t) = Inputs(rng);
            var discount = Math.Exp(-r * t);
            var reference = new BlackCalculator(Option.Type.Call, k, s / discount, sigma * Math.Sqrt(t), discount);
            var vega = reference.vega(t);
            var timeValue = reference.value() - Math.Max(0, s - k * discount);
            // Deep in- or out-of-the-money calls carry no volatility information at double precision.
            if (vega < 1e-2 || timeValue < 1e-4)
                continue;

            var implied = BlackScholesCalculator.ImpliedVolatility(reference.value(), s, k, r, t);
            // Meridian solves its own price to 1e-6, and its CDF differs from QLNet's by the budget,
            // so the volatility error is bounded by (1e-6 + price budget) / vega.
            var budget = (1e-6 + NcdfErrorBudget * (s + k * discount)) / vega + 1e-9;
            if (implied is null || Math.Abs(implied.Value - sigma) > budget)
                failures.Add($"seed={Seed + 1} #{i} S={s:R} K={k:R} vol={sigma:R} T={t:R}: implied={implied?.ToString("R") ?? "null"} budget={budget:R}");
            compared++;
        }

        compared.Should().BeGreaterThan(500);
        failures.Should().BeEmpty();
    }

    [Theory]
    // Regression cases first found by the QLNet differential: the unbracketed solve returned null for
    // these ordinary out-of-the-money calls (the covered-call strategy then fell back to 20 % vol) ...
    [InlineData(103.69540236363905, 133.9592215149652, 0.03, 0.17731497256425904, 1.0947897806465094)]
    [InlineData(308.6342693602826, 430.21046019407305, 0.01, 0.8659068675785823, 0.15778992278449505)]
    // ... and reported the 0.001 clamp floor as the volatility of this short-dated one.
    [InlineData(417.921192579866, 538.1058393928047, 0.02, 0.8651320282440317, 0.008347793412135766)]
    public void Implied_volatility_solves_out_of_the_money_calls_and_never_reports_the_clamp_floor(
        double s, double k, double r, double sigma, double t)
    {
        var discount = Math.Exp(-r * t);
        var price = new BlackCalculator(Option.Type.Call, k, s / discount, sigma * Math.Sqrt(t), discount).value();

        var implied = BlackScholesCalculator.ImpliedVolatility(price, s, k, r, t);

        implied.Should().NotBeNull();
        implied!.Value.Should().NotBe(BlackScholesCalculator.MinImpliedVolatility);
        BlackScholesCalculator.CallPrice(s, k, r, implied.Value, t).Should().BeApproximately(price, 1e-6);
    }

    [Theory]
    [InlineData(100.0)]
    [InlineData(250.0)]
    public void Implied_volatility_refuses_prices_at_or_above_the_underlying(double price)
        => BlackScholesCalculator.ImpliedVolatility(price, 100, 90, 0.02, 0.5).Should().BeNull();

    private static (double S, double K, double R, double Sigma, double T) Inputs(Random rng)
    {
        var s = 5 + rng.NextDouble() * 495;
        var k = s * (0.6 + rng.NextDouble() * 0.8);
        var r = rng.NextDouble() * 0.08 - 0.01;
        var sigma = 0.05 + rng.NextDouble() * 1.2;
        var t = 1.0 / 365 + rng.NextDouble() * 3;
        return (s, k, r, sigma, t);
    }
}
