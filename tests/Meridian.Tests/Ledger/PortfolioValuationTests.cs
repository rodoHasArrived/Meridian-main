using FluentAssertions;
using FsCheck.Xunit;
using Meridian.FSharp.Ledger;
using Meridian.Ledger;

namespace Meridian.Tests.Ledger;

public sealed class PortfolioValuationTests
{
    private static readonly PositionMark Foreign = new("broker/ACME/1", "EUR", 10m, 2m, 100m, 110m, 6m, 1.20m, 2m);
    private static readonly PositionMark Short = new("broker/INDEX/1", "USD", -2m, 100m, -700m, -700m, 3m, null, 0m);

    [Fact]
    public void Translation_separates_local_price_currency_and_accrued_interest_from_fees_and_liabilities()
    {
        var valuation = PortfolioValuation.Evaluate("USD", 1000m, 100m, 12m, [Foreign, Short]);
        valuation.Failures.Should().BeEmpty();
        valuation.NetAssetValue.Should().Be(1000m + 144m + 2.4m - 600m - 100m - 12m);
        var first = valuation.Positions[0];
        first.MarketValue.Should().Be(144m);
        first.PriceGain.Should().Be(24m);
        first.CurrencyGain.Should().Be(10m);
        first.AccruedInterest.Should().Be(2.4m);
        valuation.Positions[1].UnrealizedGain.Should().Be(100m);
        NavPerUnitCalculator.ComputeNavPerUnit(valuation.NetAssetValue!.Value, 3m, 1m).Should().Be(144.8m);
    }

    [Fact]
    public void Lots_can_have_different_historical_rates_but_must_share_a_closing_rate()
    {
        PositionMark AnotherLot(decimal fx) => new("broker/ACME/2", " eur ", 10m, 2m, 100m, 115m, 6m, fx, 0m);
        var valid = PortfolioValuation.Evaluate("USD", 0m, 0m, 0m, [Foreign, AnotherLot(1.20m)]);
        valid.NetAssetValue.Should().Be(290.4m);
        valid.Positions.Sum(x => x.CurrencyGain).Should().Be(15m);

        var mixed = PortfolioValuation.Evaluate("USD", 0m, 0m, 0m, [Foreign, AnotherLot(1.19m)]);
        mixed.NetAssetValue.Should().BeNull();
        var failure = mixed.Failures.Should().ContainSingle().Which;
        failure.Key.Should().Be("broker/ACME/2");
        failure.Issue.Should().Be(MarkIssue.ConflictingFx);
    }

    [Fact]
    public void Missing_observations_invalid_overrides_and_duplicates_withhold_the_total()
    {
        PositionMark[] positions =
        [
            Foreign, Foreign,
            new("missing", "USD", 1m, 1m, 3m, 3m, null, null, 0m),
            new("fx", "CAD", 1m, 1m, 3m, 2m, 3m, null, 0m),
            new("domestic", " usd ", 1m, 1m, 3m, 3m, 4m, 1.01m, 0m),
            new("invalid", "US$", 1m, 1m, 3m, 3m, 4m, 1m, 0m),
            new("basis", "USD", 1m, 1m, 3m, 4m, 4m, null, 0m),
            new("overflow", "USD", decimal.MaxValue, 100m, 1m, 1m, 4m, null, 0m)
        ];
        var valuation = PortfolioValuation.Evaluate("USD", 0m, 0m, 0m, positions);
        valuation.NetAssetValue.Should().BeNull();
        valuation.Failures.Select(f => f.Issue).Should().Equal(
            MarkIssue.DuplicateKey, MarkIssue.MissingPrice, MarkIssue.MissingFx, MarkIssue.InvalidFx,
            MarkIssue.InvalidPosition, MarkIssue.InconsistentBasis, MarkIssue.ArithmeticOverflow);
        valuation.Positions.Should().ContainSingle();
    }

    [Property(MaxTest = 1000, Replay = "20261222,321")]
    public void Mark_reversal_and_translation_conserve_economic_value(int a, int b, int c, int d)
    {
        var cost = Math.Abs((decimal)a) / 100m;
        var approved = Math.Abs((decimal)b) / 100m;
        var functional = cost * 1.21m;
        var rate = 0.01m + Math.Abs((decimal)c) / 100m;
        var prior = (decimal)d / 100m;
        var value = PortfolioValuation.Evaluate("USD", 0m, 0m, 0m,
            [new PositionMark("lot", "EUR", 5m, 1m, cost, functional, approved, rate, 0m)]);
        var position = value.Positions.Single();
        (position.UnrealizedGain + functional).Should().Be(5m * approved * rate);
        var change = PortfolioValuation.Changes(position.MarketValue, functional, prior);
        var reversal = PortfolioValuation.Changes(prior, functional, position.MarketValue);
        (prior + change.CarryingAdjustment + reversal.CarryingAdjustment).Should().Be(prior);
        PortfolioValuation.Changes(position.MarketValue, functional, position.MarketValue)
            .CarryingAdjustment.Should().Be(0m);
    }

    [Fact]
    public void Relief_validates_the_plan_before_observing_basis_and_reads_each_selector_once()
    {
        var visits = new List<string>();
        decimal Quantity(int id)
        { visits.Add($"Q{id}"); return 2; }
        decimal Basis(int id)
        { visits.Add($"B{id}"); return 12; }
        LotSlice<int>[] valid = [new(1, 2m, true), new(2, 1m, false)];
        LotBasisRelief.Allocate(valid, Quantity, Basis).Sum(x => x.CostBasis).Should().Be(18);
        visits.Should().Equal("Q1", "Q2", "B1", "B2");
        visits.Clear();
        LotBasisRelief.Allocate(valid, Quantity, Basis, new(4m, 24m)).Sum(x => x.CostBasis).Should().Be(18);
        visits.Should().Equal("Q1", "Q2");
        visits.Clear();
        Assert.Throws<ArgumentException>(() => LotBasisRelief.Allocate(
            [valid[0], new LotSlice<int>(2, 1m, true)], Quantity, Basis));
        visits.Should().Equal("Q1", "Q2");
        visits.Clear();
        Assert.Throws<OverflowException>(() => LotBasisRelief.Allocate(
            [new LotSlice<int>(1, decimal.MaxValue, true), valid[1]], Quantity, Basis));
        visits.Should().BeEmpty();
    }

    [Fact]
    public void A_partial_pool_conserves_basis_at_the_last_decimal_for_mixed_relief_quantities()
    {
        for (var offset = 0; offset < 8; offset++)
        {
            var lots = Enumerable.Range(0, 16)
                .Select(i => new LotSlice<int>(i, i % 3 == 0 ? 10 + i : (i + offset + 1) / 11m, i % 3 == 0))
                .ToArray();
            var pool = new LotBasisPool(280m, 1732m);
            var target = pool.CostBasis * lots.Sum(lot => lot.Quantity) / pool.Quantity;
            var result = LotBasisRelief.Allocate(lots, i => 10 + i, _ => throw new InvalidOperationException(), pool);
            result.Sum(lot => lot.CostBasis).Should().Be(target);
            for (var i = 0; i < lots.Length - 1; i++)
                result[i].CostBasis.Should().Be(pool.CostBasis * lots[i].Quantity / pool.Quantity);
        }
    }

    [Fact]
    public void Selectors_cannot_redirect_a_frozen_relief_plan()
    {
        LotSlice<int>[] plan = [new(1, 1m, true), new(2, 1m, true)];
        var result = LotBasisRelief.Allocate(plan, _ =>
        {
            plan[1] = new(3, 1m, true);
            return 1m;
        }, id => id * 10m);
        result.Select(item => item.Lot).Should().Equal(1, 2);
        result.Sum(item => item.CostBasis).Should().Be(30m);
    }

    [Property(MaxTest = 1000, Replay = "20261222,1337")]
    public void All_positive_pool_parcels_reconcile_to_the_retained_basis(int a, int b)
    {
        int count = 1 + (int)((uint)a % 180);
        var basis = 0.01m + Math.Abs((decimal)b) / 100m;
        var lots = Enumerable.Range(1, count).Select(i => new LotSlice<int>(i, i, true)).ToArray();
        var pool = new LotBasisPool(lots.Sum(l => l.Quantity), basis);
        var closed = LotBasisRelief.Allocate(lots, i => i, _ => throw new InvalidOperationException(), pool);
        closed.Sum(l => l.CostBasis).Should().Be(basis);
        closed.Sum(l => l.Quantity).Should().Be(pool.Quantity);
        closed.All(l => l.CostBasis > 0m && l.ClosesLot).Should().BeTrue();
    }
}
