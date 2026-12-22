using FluentAssertions;
using FsCheck.Xunit;
using Meridian.Contracts.FixedIncome;
using Meridian.FSharp.Pricing;
using Meridian.FSharp.Risk;
using RiskScenarios = Meridian.FSharp.Risk.Scenarios;

namespace Meridian.Tests.Risk;

public sealed class PortfolioScenarioTests
{
    private static MarketShock Shock(decimal depth = 0.5m) =>
        new(-0.10m, 200m, 100m, 0.15, 3m, depth, new Dictionary<string, decimal> { ["EUR"] = -0.1m });

    private static ScenarioHolding Equity(string key = "equity", decimal rate = 1.2m) => new(
        key, "company", "Tech", "Equity", "EUR", rate, 100, 1, RiskInstrument.NewEquity(100),
        new LiquidityAssumption(1000, 0.1m, 0.01m), new Dictionary<string, decimal> { ["growth"] = 1.5m });

    [Fact]
    public void Multiple_shocks_reconcile_fx_rate_equity_liquidity_and_full_option_repricing()
    {
        var bond = new BondTerms([new BondPricingCashFlow(105, 1)], 0.05m, BondYieldConvention.AnnualEffective, 1, 0);
        var call = new OptionSpec(OptionKind.Call, 100, 100, 0.05, 0, 0.2, 1);
        ScenarioHolding[] holdings =
        [
            Equity(),
            new("bond", "government", "Govt", "Bond", "USD", 1, 10, 1, RiskInstrument.NewBond(bond),
                new LiquidityAssumption(100, 0.10m, 0.02m), new Dictionary<string, decimal>()),
            new("short call", "company", "Tech", "Option", "USD", 1, -1, 100, RiskInstrument.NewVanilla("SPY", call, 0),
                new LiquidityAssumption(100, 0.10m, 0.03m), new Dictionary<string, decimal>())
        ];
        var report = RiskScenarios.Evaluate("USD", 15000m, 15000m, 0.1m, holdings, Shock());
        var equity = report.Positions[0];
        equity.Baseline.Should().Be(12000m);
        equity.Stressed.Should().Be(9720m);
        equity.MarketPnl.Should().Be(-1200);
        equity.CurrencyPnl.Should().Be(-1080);
        equity.LiquidationDays.Should().Be(2);
        equity.LiquidationCost.Should().Be(9720m * 0.03m / 2m);
        report.Factors["GROWTH"].Should().Be(18000m);
        report.ByCurrency.Single(b => b.Name == "EUR").Net.Should().Be(12000);
        report.BySector.Sum(s => s.Gross).Should().Be(report.Gross);
        report.ByIssuer.Sum(s => s.Net).Should().Be(report.Net);
        report.Positions[1].Stressed.Should().BeApproximately(1050m / 1.08m, 1e-10m);
        report.BondDv01.Should().BeApproximately(0.1m / 1.05m, 1e-10m);
        report.Positions[2].Baseline.Should().BeApproximately(-1045.0584m, 0.002m);
        var shocked = BlackScholes.European(new OptionSpec(OptionKind.Call, 90, 100, 0.07, 0, 0.35, 1));
        report.Positions[2].Stressed.Should().BeApproximately(-100m * (decimal)shocked.Price, 1e-9m);
        report.Greeks.Single().Delta.Should().BeApproximately(-63.683m, 0.001m);
        report.Greeks.Single().Vega.Should().BeNegative();
        report.Pnl.Should().Be(report.Positions.Sum(p => p.CurrencyPnl + p.MarketPnl));
        report.StressedEquity.Should().Be(15000 + report.Pnl);
        report.Drawdown.Breached.Should().BeTrue();
        report.LiquidationDays.Should().Be(2);
    }

    [Fact]
    public void Portfolios_do_not_net_unrelated_deltas_or_estimate_exit_cost_at_zero_depth()
    {
        var terms = new OptionSpec(OptionKind.Put, 100, 100, 0.04, 0, 0.2, 1);
        ScenarioHolding Put(string key, string underlying, decimal quantity, double spot = 100) =>
            new(key, "issuer", "Tech", "option", "USD", 1, quantity, 100,
                RiskInstrument.NewVanilla(underlying, new OptionSpec(terms.Kind, spot, terms.Strike, terms.Rate, 0, 0.2, 1), 0), new LiquidityAssumption(500, 0.1m, 0.01m),
                new Dictionary<string, decimal>());
        var report = RiskScenarios.Evaluate("USD", 10000, 10000, 0.1m,
            [Put("long", "A", 1), Put("short", "B", -1), Put("another", "A", 2)], Shock(0));
        report.Greeks.Should().HaveCount(2);
        report.Greeks[0].Delta.Should().Be(-3 * report.Greeks[1].Delta);
        report.LiquidationCost.Should().BeNull();
        report.LiquidationDays.Should().BeNull();
        Assert.Throws<ArgumentException>(() => RiskScenarios.Evaluate("USD", 100, 100, 0.1m,
            [Equity(), Equity("equity2", 1.1m)], Shock()));
        Assert.Throws<ArgumentException>(() => RiskScenarios.Evaluate("USD", 100, 100, 0.1m,
            [Equity(), Equity(" EQUITY ")], Shock()));
        Assert.Throws<ArgumentException>(() => RiskScenarios.Evaluate("USD", 100, 100, 0.1m,
            [Put("long", "SPY", 1), Put("short", " spy ", -1, 110)], Shock()));
        PortfolioRisk.Drawdown(100m, 90m, 0.10m).Breached.Should().BeTrue();
    }

    [Fact]
    public void Tail_integrates_a_fractional_rank_without_mutating_or_expanding_tied_observations()
    {
        double[] returns = [-0.08, 0.1, -0.1, -0.08, 0, -0.08];
        var tail = PortfolioRisk.Historical(returns, 0.75m);
        tail.LowerReturnQuantile.Should().Be(-0.08);
        tail.ValueAtRisk.Should().Be(0.08);
        tail.ExpectedShortfall.Should().BeApproximately((0.10 + 0.04) / 1.5, 1e-14);
        returns[0].Should().Be(-0.08);
        var weighted = PortfolioRisk.WeightedHistory([1m, -0.5m],
            new double[,] { { 0.01, 0.04 }, { -0.2, -0.1 }, { -0.1, 0.2 }, { 0.02, 0.01 } }, 0.5m);
        weighted.ValueAtRisk.Should().BeApproximately(0.15, 1e-12);
        weighted.ExpectedShortfall.Should().BeApproximately(0.175, 1e-12);
        Assert.Throws<ArgumentException>(() => PortfolioRisk.Historical(returns, 0.95m));
        Assert.Throws<ArgumentException>(() => PortfolioRisk.Historical([0.0, double.NaN], 0.5m));
    }

    [Fact]
    public void Tail_contributions_add_up_and_share_a_tied_cutoff_without_depending_on_row_order()
    {
        // Mass is 6 * 0.25 = 1.5: all of the -10% row, then half a row shared by three tied -8% rows.
        // Tail mean = (0.10 + 0.5 * 0.08) / 1.5. Only the first tied row draws its loss from B.
        double[,] rows = { { -0.10, 0 }, { 0, -0.08 }, { -0.08, 0 }, { -0.08, 0 }, { 0, 0 }, { 0.1, 0 } };
        double[,] shuffled = { { -0.08, 0 }, { 0.1, 0 }, { -0.08, 0 }, { 0, 0 }, { 0, -0.08 }, { -0.10, 0 } };
        foreach (var returns in new[] { rows, shuffled })
        {
            var tail = PortfolioRisk.TailContributions([1m, 1m], returns, 0.75m);
            tail.TailWeights.Sum().Should().BeApproximately(1, 1e-14);
            tail.Contributions[1].Should().BeApproximately(0.5 / 3 * 0.08 / 1.5, 1e-14);
            tail.Contributions[0].Should().BeApproximately((0.10 + 2 * (0.5 / 3) * 0.08) / 1.5, 1e-14);
            tail.Contributions.Sum().Should().BeApproximately(tail.Loss.ExpectedShortfall, 1e-14);
        }

        var hedge = PortfolioRisk.TailContributions([1m, -0.5m], new double[,] { { -0.1, -0.1 }, { 0, 0 } }, 0.5m);
        hedge.Contributions.Should().Equal(0.1, -0.05);
        hedge.Loss.ExpectedShortfall.Should().BeApproximately(0.05, 1e-15);
    }

    [Fact]
    public void Sample_covariance_and_signed_volatility_contributions_reconcile_even_with_a_hedge()
    {
        double[,] observations = { { -0.1, -0.2, 0 }, { 0, 0, 0 }, { 0.1, 0.2, 0 } };
        var report = PortfolioRisk.Diversification([1m, -0.25m, 0m], observations, 4);
        report.AnnualCovariance[0, 1].Should().BeApproximately(0.08, 1e-14);
        report.Correlation[1, 0].Should().BeApproximately(1, 1e-14);
        report.Correlation[2, 1].Should().BeNull();
        report.AnnualVolatility.Should().BeApproximately(0.1, 1e-14);
        report.VolatilityContributions[0].Should().BeApproximately(0.2, 1e-14);
        report.VolatilityContributions[1].Should().BeApproximately(-0.1, 1e-14);
        var flat = PortfolioRisk.Diversification([1m, -0.5m, 0m], observations, 4);
        flat.AnnualVolatility.Should().Be(0);
        flat.VolatilityContributions.Should().OnlyContain(value => value == null);
        var offset = PortfolioRisk.Diversification([0.1m, 0.2m, -0.3m],
            new double[,] { { 0.05, 0.05, 0.05 }, { -0.05, -0.05, -0.05 } }, 252);
        offset.AnnualVolatility.Should().Be(0);
        offset.VolatilityContributions.Should().OnlyContain(value => value == null);
        observations[0, 2] = double.NaN;
        Assert.Throws<ArgumentException>(() => PortfolioRisk.Diversification([1m, -0.25m, 0m], observations, 4));
    }

    [Fact]
    public void A_many_leg_hedge_removes_only_numerical_noise_and_retains_a_one_basis_point_exposure()
    {
        decimal[] weights = [.. Enumerable.Repeat(0.002m, 500), -1m];
        var returns = new double[2, weights.Length];
        for (var i = 0; i < weights.Length; i++)
        {
            returns[0, i] = 0.05;
            returns[1, i] = -0.05;
        }

        foreach (var order in new[] { weights, weights.Reverse().ToArray() })
        {
            var flat = PortfolioRisk.Diversification(order, returns, 252);
            flat.AnnualVolatility.Should().Be(0);
            flat.VolatilityContributions.Should().OnlyContain(value => value == null);
            PortfolioRisk.WeightedHistory(order, returns, 0.5m).ExpectedShortfall.Should().Be(0);
        }

        weights[^1] = -0.9999m;
        var exposed = PortfolioRisk.Diversification(weights, returns, 252);
        exposed.AnnualVolatility.Should().BeApproximately(0.0001 * 0.05 * Math.Sqrt(2 * 252), 1e-15);
        exposed.VolatilityContributions.Sum(value => value!.Value).Should().BeApproximately(exposed.AnnualVolatility, 1e-12);
        PortfolioRisk.WeightedHistory(weights, returns, 0.5m).ValueAtRisk.Should().BeApproximately(0.000005, 1e-16);
    }

    [Property(MaxTest = 1000, Replay = "20261227,327")]
    public void Contributions_match_direct_volatility_of_the_weighted_series(int seed)
    {
        var random = new Random(seed);
        var observations = new double[20, 3];
        var combined = new double[20];
        for (var i = 0; i < combined.Length; i++)
        {
            for (var j = 0; j < 3; j++)
                observations[i, j] = random.NextDouble() * 0.02 - 0.01;
            combined[i] = observations[i, 0] * 0.5 - observations[i, 1] * 0.25 + observations[i, 2];
        }
        var average = combined.Average();
        var expected = Math.Sqrt(252 * combined.Sum(v => (v - average) * (v - average)) / 19);
        var report = PortfolioRisk.Diversification([0.5m, -0.25m, 1m], observations, 252);
        report.AnnualVolatility.Should().BeApproximately(expected, 1e-13);
        report.VolatilityContributions.Sum(x => x!.Value).Should().BeApproximately(expected, 1e-13);
    }

    [Property(MaxTest = 1000, Replay = "20261221,751")]
    public void Tail_risk_is_deterministic_and_never_better_than_the_cutoff(int seed)
    {
        var random = new Random(seed);
        var sample = Enumerable.Range(0, 41).Select(_ => random.NextDouble() - 0.5).ToArray();
        var tail = PortfolioRisk.Historical(sample, 0.95m);
        var sorted = sample.Order().ToArray();
        tail.ValueAtRisk.Should().Be(-sorted[2]);
        tail.ExpectedShortfall.Should().BeApproximately(-(sorted[0] + sorted[1] + 0.05 * sorted[2]) / 2.05, 1e-12);
        (tail.ExpectedShortfall + 1e-14).Should().BeGreaterThanOrEqualTo(tail.ValueAtRisk);
        PortfolioRisk.Historical(sample.Reverse().ToArray(), 0.95m).Should().Be(tail);
    }
}
