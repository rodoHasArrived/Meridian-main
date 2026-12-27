using FluentAssertions;
using FsCheck.Xunit;
using Meridian.Contracts.Domain.Enums;
using Meridian.FSharp.Pricing;
using Meridian.Infrastructure.Adapters.Synthetic;
using QLNet;

namespace Meridian.Backtesting.Tests.IndependentVerification;

public sealed class OptionModelTests
{
    [Property(MaxTest = 1000, Replay = "20261221,113")]
    public void Discounted_put_call_parity_and_bounds_hold(int a, int b, int c, int d, int e)
    {
        double s = 50 + (uint)a % 200;
        double k = 50 + (uint)b % 200;
        var t = 0.005 + (uint)c % 1000 / 365.0;
        var q = (uint)d % 101 / 1000.0;
        var r = ((uint)e % 151 - 50.0) / 1000;
        var vol = 0.05 + (uint)(a ^ b) % 100 / 100.0;
        var call = BlackScholes.European(new OptionSpec(OptionKind.Call, s, k, r, q, vol, t));
        var put = BlackScholes.European(new OptionSpec(OptionKind.Put, s, k, r, q, vol, t));
        var spotPV = s * Math.Exp(-q * t);
        var strikePV = k * Math.Exp(-r * t);
        call.Price.Should().BeInRange(Math.Max(spotPV - strikePV, 0), spotPV);
        put.Price.Should().BeInRange(Math.Max(strikePV - spotPV, 0), strikePV);
        (call.Price - put.Price).Should().BeApproximately(spotPV - strikePV, 1e-11);
        (call.Delta - put.Delta).Should().BeApproximately(Math.Exp(-q * t), 1e-12);
    }

    [Theory]
    [InlineData(OptionKind.Call)]
    [InlineData(OptionKind.Put)]
    public void Dividend_paying_vanillas_match_QLNet_and_recover_implied_volatility(OptionKind kind)
    {
        var rng = new Random(12413);
        for (var i = 0; i < 500; i++)
        {
            double s = 85 + 30 * rng.NextDouble(), k = 100, q = 0.04 * rng.NextDouble();
            double r = 0.08 * rng.NextDouble() - 0.01, t = 0.5 + rng.NextDouble(), vol = 0.25 + 0.3 * rng.NextDouble();
            var discount = Math.Exp(-r * t);
            var reference = new BlackCalculator(kind == OptionKind.Call ? Option.Type.Call : Option.Type.Put,
                k, s * Math.Exp(-q * t) / discount, vol * Math.Sqrt(t), discount);
            var v = BlackScholes.European(new OptionSpec(kind, s, k, r, q, vol, t));
            v.Price.Should().BeApproximately(reference.value(), 2e-11);
            v.Delta.Should().BeApproximately(reference.delta(s), 2e-13);
            v.Gamma.Should().BeApproximately(reference.gamma(s), 1e-12);
            v.Vega.Should().BeApproximately(reference.vega(t), 1e-10);
            v.Rho.Should().BeApproximately(reference.rho(t), 2e-11);
            v.Theta.Should().BeApproximately(reference.theta(s, t), 1e-10);
            var solved = BlackScholes.ImpliedVolatility(kind, reference.value(), s, k, r, q, t, 1e-9, 100);
            solved.Status.Should().Be(CalibrationStatus.Solved);
            solved.Volatility!.Value.Should().BeApproximately(vol, 1.1e-9 / reference.vega(t));
        }
    }

    [Fact]
    public void Pricing_cdf_matches_QLNet_and_calls_increase_across_tail_boundaries()
    {
        var normal = new CumulativeNormalDistribution();
        for (int i = -9000; i <= 9000; i++)
        {
            var x = i / 1000.0;
            Meridian.FSharp.Pricing.Normal.Cdf(x).Should().BeApproximately(normal.value(x), 3e-15);
        }
        foreach (var d1 in new[] { 0.0, -3.0, -4.0, -6.0, -Math.Sqrt(50) })
        {
            var strike = 100 * Math.Exp(0.5 * 0.01 * 0.01 - d1 * 0.01);
            double Price(double spot) => BlackScholes.CallPrice(spot, strike, 0, 0.01, 1);
            Price(100.000002).Should().BeGreaterThan(Price(100));
            Price(100).Should().BeGreaterThan(Price(99.999998));
        }
    }

    [Fact]
    public void Deep_out_of_the_money_calls_and_puts_retain_the_small_tail()
    {
        // Independently evaluated with N(x) = erfc(-x / sqrt(2)) / 2.
        const double expected = 5.98174025122596e-22;
        var call = BlackScholes.European(new OptionSpec(OptionKind.Call, 100, 700, 0, 0, 0.2, 1));
        var put = BlackScholes.European(new OptionSpec(OptionKind.Put, 700, 100, 0, 0, 0.2, 1));
        call.Price.Should().BeApproximately(expected, 1e-31);
        put.Price.Should().BeApproximately(expected, 1e-31);
        call.Delta.Should().BePositive();
        put.Delta.Should().BeNegative();
        var iv = BlackScholes.ImpliedVolatility(OptionKind.Put, expected, 700, 100, 0, 0, 1, 1e-32, 100);
        iv.Volatility.Should().BeApproximately(0.2, 1e-11);
    }

    [Fact]
    public void Infeasible_and_unidentified_prices_are_never_reported_as_solved()
    {
        static VolatilityResult Solve(double mid, double years = 1, int iterations = 100)
            => BlackScholes.ImpliedVolatility(OptionKind.Put, mid, 100, 100, 0, 0, years, 1e-6, iterations);
        Solve(double.NaN).Status.Should().Be(CalibrationStatus.InvalidInput);
        Solve(20, years: 0).Volatility.Should().BeNull();
        Solve(101).Status.Should().Be(CalibrationStatus.OutsideArbitrageBounds);
        Solve(0).Status.Should().Be(CalibrationStatus.OutsideArbitrageBounds);
        var minimum = BlackScholes.European(new OptionSpec(OptionKind.Put, 100, 100, 0, 0, 0.001, 1));
        Solve(minimum.Price - 1e-8).Status.Should().Be(CalibrationStatus.OutsideSearchRange);
        Solve(minimum.Price).Volatility.Should().Be(BlackScholes.MinVolatility);
        var maximum = BlackScholes.European(new OptionSpec(OptionKind.Put, 100, 100, 0, 0, 10, 1));
        Solve(maximum.Price).Volatility.Should().Be(BlackScholes.MaxVolatility);
        Solve(maximum.Price + 1e-8).Status.Should().Be(CalibrationStatus.OutsideSearchRange);
        Solve(34, iterations: 1).Status.Should().Be(CalibrationStatus.IterationLimit);
        Solve(34, iterations: 1).Volatility.Should().BeNull();
    }

    [Fact]
    public void Deterministic_and_terminal_payoffs_use_the_correct_discounting()
    {
        var call = BlackScholes.European(new OptionSpec(OptionKind.Call, 105, 100, 0.05, 0.03, 0, 2));
        call.Price.Should().BeApproximately(105 * Math.Exp(-0.06) - 100 * Math.Exp(-0.10), 1e-12);
        var put = BinomialTree.American(new OptionSpec(OptionKind.Put, 85, 100, 0.05, 0, 0.20, 0), 32);
        put.Price.Should().Be(15);
        put.Delta.Should().Be(-1);
        put.Theta.Should().Be(0);
    }

    [Fact]
    public void American_tree_converges_to_nodividend_call_and_early_exercise_put()
    {
        var call = new OptionSpec(OptionKind.Call, 100, 100, 0.05, 0, 0.2, 1);
        var put = new OptionSpec(OptionKind.Put, 100, 100, 0.05, 0, 0.2, 1);
        var v = BinomialTree.American(call, 512);
        var exact = BlackScholes.European(call);
        v.Price.Should().BeApproximately(10.450584, 0.005);
        v.Delta.Should().BeApproximately(exact.Delta, 0.001);
        v.Gamma.Should().BeApproximately(exact.Gamma, 0.0001);
        v.Theta.Should().BeApproximately(exact.Theta, 0.02);
        v.Rho.Should().BeApproximately(exact.Rho, 0.03);
        v.Vega.Should().BeApproximately(exact.Vega, 0.03);
        var american = BinomialTree.American(put, 512);
        american.Price.Should().BeApproximately(6.090, 0.003);
        american.Price.Should().BeGreaterThan(BlackScholes.European(put).Price);
        BinomialTree.American(new OptionSpec(OptionKind.Call, 200, 100, 0, 0.2, 0.1, 1), 128)
            .Price.Should().BeApproximately(100, 1e-8);
        Assert.Throws<ArgumentException>(() => BinomialTree.American(
            new OptionSpec(OptionKind.Call, 100, 100, 0.2, 0, 0.001, 1), 2));
        Assert.Throws<ArgumentException>(() => BinomialTree.American(call, int.MaxValue));
    }

    [Fact]
    public void Immediate_exercise_greeks_follow_the_intrinsic_branch()
    {
        static OptionValue Put(double spot) => BinomialTree.American(
            new OptionSpec(OptionKind.Put, spot, 100, 0.05, 0, 0.2, 1), 2);
        var value = Put(80);
        value.Price.Should().Be(20);
        value.Delta.Should().BeApproximately((Put(80.01).Price - Put(79.99).Price) / 0.02, 1e-10);
        value.Gamma.Should().Be(0);
        value.Theta.Should().Be(0);
        value.Vega.Should().Be(0);
        value.Rho.Should().Be(0);
    }

    [Fact]
    public void Legs_include_direction_and_multiplier_and_surface_uses_total_variance()
    {
        var surface = new VolatilitySurface([90, 110], [1, 2], new double[,] { { 0.1, 0.3 }, { 0.2, 0.4 } });
        surface.Interpolate(90, 1).Should().BeApproximately(0.1, 1e-12);
        surface.Interpolate(100, 1.5).Should().BeApproximately(Math.Sqrt((0.01 + 0.09 + 0.08 + 0.32) / 6), 1e-12);
        Assert.Throws<ArgumentException>(() => surface.Interpolate(100, 3));
        Assert.Throws<ArgumentException>(() => new VolatilitySurface([100], [1, 2], new double[,] { { 0.5 }, { 0.1 } }));
        var call = new OptionSpec(OptionKind.Call, 95, 100, 0, 0, surface.Interpolate(100, 1), 1);
        var value = OptionStrategies.Value([new OptionLeg(call, 2, 100, 0), new OptionLeg(call, -1, 100, 0)]);
        value.Price.Should().BeApproximately(100 * BlackScholes.European(call).Price, 1e-10);
        value.Delta.Should().BeApproximately(100 * BlackScholes.European(call).Delta, 1e-10);
    }

    [Fact]
    public async Task Early_exercise_configuration_respects_explicit_European_contracts()
    {
        var provider = new SyntheticOptionsChainProvider { AmericanExerciseSteps = 128 };
        var expiry = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(180);
        var european = new OptionContractSpec("SPY", 1000m, expiry, OptionRight.Put, OptionStyle.European,
            Multiplier: 10, InstrumentType: InstrumentType.IndexOption);
        var quote = await provider.GetOptionQuoteAsync(european);
        quote!.Contract.Should().Be(european);
        var t = (expiry.DayNumber - DateOnly.FromDateTime(quote.Timestamp.UtcDateTime).DayNumber) / 365.0;
        var terms = new OptionSpec(OptionKind.Put, (double)quote.UnderlyingPrice, 1000, 0.04, 0, 0.25, t);
        quote.LastPrice.Should().Be((decimal)BlackScholes.European(terms).Price);
        quote.LastPrice.Should().BeLessThan(1000m - quote.UnderlyingPrice);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            provider.GetChainSnapshotAsync("SPY", expiry, ct: new CancellationToken(true)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(128)]
    public async Task Synthetic_put_reports_daily_theta_and_one_percent_vega(int steps)
    {
        var provider = new SyntheticOptionsChainProvider { AmericanExerciseSteps = steps, DividendYield = 0.01 };
        var expiry = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(180);
        var snapshot = await provider.GetChainSnapshotAsync("SPY", expiry, 2);
        var quote = snapshot!.Puts[1];
        var t = (expiry.DayNumber - DateOnly.FromDateTime(quote.Timestamp.UtcDateTime).DayNumber) / 365.0;
        var terms = new OptionSpec(OptionKind.Put, (double)quote.UnderlyingPrice, (double)quote.Contract.Strike,
            0.04, 0.01, 0.25, t);
        var v = steps == 0 ? BlackScholes.European(terms) : BinomialTree.American(terms, steps);
        quote.Theta.Should().Be((decimal)(v.Theta / 365));
        quote.Vega.Should().Be((decimal)(v.Vega / 100));
        quote.LastPrice.Should().Be((decimal)v.Price);
    }
}
