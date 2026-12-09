using FluentAssertions;
using Meridian.Backtesting.Metrics;
using QLNet;
using QlCashFlow = QLNet.CashFlow;
using QlCashFlows = QLNet.CashFlows;

namespace Meridian.Backtesting.Tests.IndependentVerification;

/// <summary>
/// Differential conformance of the backtest <see cref="XirrCalculator"/> against QLNet 1.13.2
/// (BSD-3-Clause, commit 571d01e9) <c>CashFlows.yield</c> with Actual/365 Fixed annual compounding,
/// which is the XIRR definition <c>sum CF_i / (1 + r)^(days_i / 365) = 0</c>. QLNet is a test-only
/// reference engine; its result is never used by the backtest.
/// </summary>
public sealed class QLNetXirrDifferentialTests
{
    private const int Seed = 20261207;
    private static readonly DateTimeOffset Start = new(2021, 3, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Xirr_agrees_with_QLNet_on_seeded_contribution_and_redemption_histories()
    {
        var rng = new Random(Seed);
        var failures = new List<string>();
        var compared = 0;
        for (var i = 0; i < 300; i++)
        {
            var flows = Scenario(rng, out var target);
            var meridian = XirrCalculator.Calculate(flows);
            var reference = Reference(flows);
            if (double.IsNaN(meridian))
            {
                failures.Add($"seed={Seed} #{i}: Meridian returned NaN where QLNet solved {reference:R} (target {target:R})");
                continue;
            }

            // Meridian stops when |NPV| < 1e-7 or the Newton step < 1e-7; the implied rate error is
            // bounded by that step, so agreement is asserted to 1e-6 in annual rate.
            if (Math.Abs(meridian - reference) > 1e-6)
                failures.Add($"seed={Seed} #{i}: Meridian={meridian:R} QLNet={reference:R} target={target:R}");
            compared++;
        }

        compared.Should().BeGreaterThan(250);
        failures.Should().BeEmpty();
    }

    [Theory]
    [InlineData(-0.35)]
    [InlineData(-0.02)]
    [InlineData(0.0)]
    [InlineData(0.85)]
    [InlineData(3.0)]
    public void Xirr_agrees_with_QLNet_at_extreme_returns(double rate)
    {
        var flows = new List<(DateTimeOffset, decimal)>
        {
            (Start, -1_000_000m),
            (Start.AddDays(97), -250_000.55m),
            (Start.AddDays(400), 10_000m),
        };
        var days = 800;
        var terminal = -flows.Sum(flow => (double)flow.Item2 / Math.Pow(1 + rate, (flow.Item1 - Start).TotalDays / 365.0))
            * Math.Pow(1 + rate, days / 365.0);
        flows.Add((Start.AddDays(days), (decimal)terminal));

        XirrCalculator.Calculate(flows).Should().BeApproximately(Reference(flows), 1e-6);
        Reference(flows).Should().BeApproximately(rate, 1e-8);
    }

    private static List<(DateTimeOffset, decimal)> Scenario(Random rng, out double target)
    {
        var rate = rng.NextDouble() * 0.6 - 0.15;
        target = rate;
        var flows = new List<(DateTimeOffset, decimal)> { (Start, -Math.Round((decimal)(rng.NextDouble() * 1e6) + 1000m, 2)) };
        var day = 0;
        for (var j = rng.Next(0, 8); j > 0; j--)
        {
            day += rng.Next(1, 200);
            flows.Add((Start.AddDays(day), Math.Round((decimal)((rng.NextDouble() - 0.7) * 2e5), 2)));
        }

        day += rng.Next(30, 1500);
        var pv = flows.Sum(flow => (double)flow.Item2 / Math.Pow(1 + rate, (flow.Item1 - Start).TotalDays / 365.0));
        flows.Add((Start.AddDays(day), Math.Round((decimal)(-pv * Math.Pow(1 + rate, day / 365.0)), 2)));
        return flows;
    }

    private static double Reference(IReadOnlyList<(DateTimeOffset Date, decimal Amount)> flows)
    {
        var leg = flows.Select(flow => (QlCashFlow)new SimpleCashFlow((double)flow.Amount,
            new Date(flow.Date.Day, (Month)flow.Date.Month, flow.Date.Year))).ToList();
        var settle = new Date(flows[0].Date.Day, (Month)flows[0].Date.Month, flows[0].Date.Year);
        return QlCashFlows.yield(leg, 0.0, new Actual365Fixed(), Compounding.Compounded, Frequency.Annual,
            true, settle, settle, 1e-12, 10_000, 0.1);
    }
}
