using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Xunit;

namespace Meridian.Tests.FundStructure;

/// <summary>
/// Strategy sleeves' targets netted into proposed trades for the account they share. Expected
/// figures are worked by hand from each fixture and stated beside the assertion.
/// </summary>
public sealed class SleeveTargetRebalancePlannerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);

    // Sleeve A: 100,000 with AAPL 50% and MSFT 30%. Sleeve B: 50,000 with AAPL 40% and XOM 20%.
    // Prices AAPL 200, MSFT 400, XOM 100.
    // A wants AAPL 50,000/200 = 250 and MSFT 30,000/400 = 75. B wants AAPL 20,000/200 = 100 and XOM 10,000/100 = 100.
    // Net targets: AAPL 350, MSFT 75, XOM 100. Held: AAPL 300, MSFT 100.
    // Trades: buy AAPL 50 (10,000), sell MSFT 25 (10,000), buy XOM 100 (10,000).
    private static readonly SleeveTargetBook[] Books =
    [
        new("sleeve-a", 100_000m, [new("AAPL", 0.5m), new("MSFT", 0.3m)]),
        new("sleeve-b", 50_000m, [new("aapl", 0.4m), new("XOM", 0.2m)]),
    ];

    private static readonly SleeveRebalanceHolding[] Held = [new("AAPL", 300m), new("MSFT", 100m)];
    private static readonly SleeveRebalancePrice[] Marks = [new("AAPL", 200m), new("MSFT", 400m), new("XOM", 100m)];

    [Fact]
    public void SleeveTargetsAreAddedPerSymbolAndComparedWithActualHoldings()
    {
        var plan = Plan(25_000m);

        plan.Policy.Should().Be("net-targets-whole-units-settled-cash-v1");
        plan.IsComplete.Should().BeTrue();
        plan.Lines.Select(line => line.Symbol).Should().Equal("AAPL", "MSFT", "XOM");

        var aapl = plan.Lines[0];
        aapl.TargetQuantity.Should().Be(350m);
        aapl.Contributions.Select(item => (item.SleeveId, item.DesiredQuantity)).Should().Equal(("sleeve-a", 250m), ("sleeve-b", 100m));
        (aapl.Side, aapl.ProposedQuantity, aapl.ProposedNotional).Should().Be((SleeveRebalanceSide.Buy, 50m, 10_000m));

        var msft = plan.Lines[1];
        (msft.Side, msft.ProposedQuantity, msft.ProposedNotional).Should().Be((SleeveRebalanceSide.Sell, 25m, 10_000m));

        var xom = plan.Lines[2];
        (xom.HeldQuantity, xom.Side, xom.ProposedQuantity).Should().Be((0m, SleeveRebalanceSide.Buy, 100m));

        plan.TotalCapital.Should().Be(150_000m);
        plan.TradedNotional.Should().Be(30_000m);
        plan.Turnover.Should().Be(0.2m); // 30,000 / 150,000
        aapl.Explanation.Should().Contain("sleeve-a 250 + sleeve-b 100 = 350").And.Contain("buy 50 at 200 = 10000");
    }

    [Fact]
    public void SleeveSummariesShowCapitalLeftUntargeted()
    {
        var plan = Plan(25_000m);

        // A targets 80% of 100,000; B targets 60% of 50,000.
        plan.Sleeves.Select(sleeve => (sleeve.SleeveId, sleeve.TargetedNotional, sleeve.UntargetedCapital))
            .Should().Equal(("sleeve-a", 80_000m, 20_000m), ("sleeve-b", 30_000m, 20_000m));
    }

    [Fact]
    public void PurchasesWithinSettledCash_AreFundedInFullWithCostsAndWithoutSaleProceeds()
    {
        var plan = Plan(25_000m, policy: new(CostBasisPoints: 10m));

        // Cost 10 bp of 30,000 traded = 30. Required = buys 20,000 + 30; the 10,000 sale is not counted.
        plan.Funding.Status.Should().Be(SleeveRebalanceFundingStatus.Funded);
        plan.Funding.BuyNotional.Should().Be(20_000m);
        plan.Funding.SellNotional.Should().Be(10_000m);
        plan.Funding.EstimatedCost.Should().Be(30m);
        plan.Funding.CashRequired.Should().Be(20_030m);
        plan.Funding.AvailableCash.Should().Be(25_000m);
        plan.Funding.Shortfall.Should().BeNull();
        plan.Lines.Should().OnlyContain(line => line.FundedQuantity == line.ProposedQuantity);
    }

    [Fact]
    public void CashShortfall_ScalesEveryPurchaseByTheSameFactorAndLeavesSalesWhole()
    {
        var plan = Plan(10_030m, policy: new(CostBasisPoints: 10m));

        // Required 20,030 against 10,030: short 10,000. Sale cost is 10, leaving 10,020 for purchases
        // that need 20,020 with cost: factor 0.5004…; AAPL floor(50 × f) = 25, XOM floor(100 × f) = 50.
        plan.Funding.Status.Should().Be(SleeveRebalanceFundingStatus.Shortfall);
        plan.Funding.Shortfall.Should().Be(10_000m);
        plan.Lines.Single(line => line.Symbol == "AAPL").FundedQuantity.Should().Be(25m);
        plan.Lines.Single(line => line.Symbol == "XOM").FundedQuantity.Should().Be(50m);
        plan.Lines.Single(line => line.Symbol == "MSFT").FundedQuantity.Should().Be(25m);
        plan.Funding.FundedBuyNotional.Should().Be(10_000m); // 25 × 200 + 50 × 100
        plan.Lines.Single(line => line.Symbol == "AAPL").ProposedQuantity.Should().Be(50m, "the proposal itself is not rewritten by the cash check");
        plan.Diagnostics.Should().Contain(item => item.Code == "rebalance.cash-shortfall" && item.Message.Contains("not settled"));
    }

    [Fact]
    public void FundedPurchasesNeverCostMoreThanAvailableCash()
    {
        var plan = Plan(7_777m, policy: new(CostBasisPoints: 25m));

        var costRate = 25m / 10_000m;
        var spent = plan.Lines.Where(line => line.Side == SleeveRebalanceSide.Buy).Sum(line => line.FundedQuantity!.Value * line.Price!.Value * (1m + costRate))
            + plan.Lines.Where(line => line.Side == SleeveRebalanceSide.Sell).Sum(line => line.EstimatedCost!.Value);
        spent.Should().BeLessThanOrEqualTo(7_777m);
    }

    [Fact]
    public void SaleProceedsFundPurchasesOnlyWhenThePolicySaysSo()
    {
        var plan = Plan(10_030m, policy: new(CostBasisPoints: 10m, CountSaleProceeds: true));

        // Required = 20,000 + 30 − 10,000 = 10,030, exactly the settled cash.
        plan.Funding.CashRequired.Should().Be(10_030m);
        plan.Funding.Status.Should().Be(SleeveRebalanceFundingStatus.Funded);
    }

    [Fact]
    public void BuyingPowerIsReportedAndNeverFundsThePlan()
    {
        var plan = Plan(5_000m, buyingPower: 200_000m);

        plan.Funding.Status.Should().Be(SleeveRebalanceFundingStatus.Shortfall);
        plan.Funding.BuyingPower.Should().Be(200_000m);
        plan.Funding.FundedBuyNotional.Should().BeLessThanOrEqualTo(5_000m);
        plan.Diagnostics.Should().Contain(item => item.Code == "rebalance.funding-would-borrow");
    }

    [Fact]
    public void UnknownSettledCash_IsNotEvaluatedRatherThanTreatedAsZeroOrUnlimited()
    {
        var plan = Plan(null, buyingPower: 500_000m);

        plan.Funding.Status.Should().Be(SleeveRebalanceFundingStatus.NotEvaluated);
        plan.Funding.AvailableCash.Should().BeNull();
        plan.Funding.Shortfall.Should().BeNull();
        plan.Lines.Should().OnlyContain(line => line.FundedQuantity == null);
        plan.Lines.Single(line => line.Symbol == "AAPL").ProposedQuantity.Should().Be(50m);
        plan.Diagnostics.Should().Contain(item => item.Code == "rebalance.cash-unknown");
    }

    [Fact]
    public void WorkingOrdersCountAsIfTheyFillAndTheirCashIsHeldBack()
    {
        var plan = Plan(25_000m, working: [new("ord-1", "AAPL", SleeveRebalanceSide.Buy, 20m, LimitPrice: 190m)]);

        // AAPL: held 300 + working 20 = 320; target 350; buy 30 = 6,000, not 50.
        var aapl = plan.Lines.Single(line => line.Symbol == "AAPL");
        (aapl.WorkingBuyQuantity, aapl.ProposedQuantity, aapl.ProposedNotional).Should().Be((20m, 30m, 6_000m));
        // The working buy holds 20 × 190 = 3,800 of the 25,000.
        plan.Funding.WorkingBuyReserve.Should().Be(3_800m);
        plan.Funding.AvailableCash.Should().Be(21_200m);
        plan.Funding.Status.Should().Be(SleeveRebalanceFundingStatus.Funded); // 16,000 of purchases
    }

    [Fact]
    public void WorkingOrderAgainstTheProposedTrade_IsFlagged()
    {
        var plan = Plan(25_000m, working: [new("ord-1", "AAPL", SleeveRebalanceSide.Sell, 10m)]);

        // Held 300 less the working sale of 10 = 290; target 350; buy 60.
        plan.Lines.Single(line => line.Symbol == "AAPL").ProposedQuantity.Should().Be(60m);
        plan.Diagnostics.Should().Contain(item => item.Code == "rebalance.working-order-opposes" && item.Symbol == "AAPL");
    }

    [Fact]
    public void WorkingBuyWithNoLimitAndNoPrice_LeavesTheCashCheckUnevaluated()
    {
        var plan = Plan(25_000m, working: [new("ord-9", "ZZZ", SleeveRebalanceSide.Buy, 5m)]);

        plan.Funding.Status.Should().Be(SleeveRebalanceFundingStatus.NotEvaluated);
        plan.Funding.WorkingBuyReserve.Should().BeNull();
        plan.Diagnostics.Should().Contain(item => item.Code == "rebalance.working-buy-unpriced");
        plan.Lines.Single(line => line.Symbol == "ZZZ").Status.Should().Be(SleeveRebalanceLineStatus.OutsideTargets);
    }

    [Fact]
    public void OpposingSleeves_CancelBeforeAnythingIsTraded()
    {
        // A: 100,000 × 20% / 250 = 80 long. B: 50,000 × −20% / 250 = 40 short. Net 40; 40 cancel = 10,000.
        var plan = SleeveTargetRebalancePlanner.Plan(new("acct-1", "usd", 100_000m, null, null,
            [new("sleeve-a", 100_000m, [new("TSLA", 0.2m)]), new("sleeve-b", 50_000m, [new("TSLA", -0.2m)])],
            null, [new("TSLA", 250m)], null, new(AllowShort: true)));

        var line = plan.Lines.Single();
        line.SleevesOppose.Should().BeTrue();
        (line.TargetQuantity, line.OffsetQuantity, line.ProposedQuantity).Should().Be((40m, 40m, 40m));
        plan.OffsetNotional.Should().Be(10_000m);
        plan.TradedNotional.Should().Be(10_000m, "the account trades the net 40, not 80 bought and 40 sold");
        plan.Currency.Should().Be("USD");
        plan.Diagnostics.Should().Contain(item => item.Code == "rebalance.sleeves-oppose");
    }

    [Fact]
    public void DesiredQuantitiesTruncateTowardZeroOnBothSides()
    {
        // 10,000 × 50% / 333 = 15.015 → 15; the short of the same size → −15.
        var plan = SleeveTargetRebalancePlanner.Plan(new("acct-1", "USD", 50_000m, null, null,
            [new("long", 10_000m, [new("AAA", 0.5m)]), new("short", 10_000m, [new("BBB", -0.5m)])],
            null, [new("AAA", 333m), new("BBB", 333m)], null, new(AllowShort: true)));

        plan.Lines.Select(line => line.TargetQuantity).Should().Equal(15m, -15m);
        plan.Lines[1].Side.Should().Be(SleeveRebalanceSide.Sell);
        plan.Diagnostics.Should().Contain(item => item.Code == "rebalance.short-target" && item.Symbol == "BBB");
    }

    [Fact]
    public void SleevesWithinALimitAlone_CanBreachItTogether()
    {
        var plan = Plan(25_000m, policy: new(MaximumSymbolWeight: 0.4m));

        // AAPL net 350 × 200 = 70,000 of 150,000 = 46.67%. Sleeve A alone is 50,000 / 150,000 = 33.3%.
        var finding = plan.Diagnostics.Single(item => item.Code == "rebalance.concentration-exceeded");
        finding.Symbol.Should().Be("AAPL");
        finding.Message.Should().Contain("46.67%").And.Contain("No sleeve exceeds the limit alone");
        plan.Lines.Single(line => line.Symbol == "AAPL").TargetQuantity.Should().Be(350m, "a limit is reported, never applied by trimming");
        plan.Lines.Single(line => line.Symbol == "AAPL").TargetWeightOfCapital.Should().Be(0.466667m);
    }

    [Fact]
    public void TurnoverAboveBudget_IsReported()
    {
        Plan(25_000m, policy: new(TurnoverBudget: 0.1m)).Diagnostics.Should().Contain(item => item.Code == "rebalance.turnover-over-budget");
        Plan(25_000m, policy: new(TurnoverBudget: 0.2m)).Diagnostics.Should().NotContain(item => item.Code == "rebalance.turnover-over-budget");
    }

    [Fact]
    public void SleeveCapitalBeyondWhatTheAccountHolds_IsReported()
    {
        // Settled 25,000 + AAPL 300 × 200 + MSFT 100 × 400 = 125,000 against 150,000 of sleeve capital.
        var finding = Plan(25_000m).Diagnostics.Single(item => item.Code == "rebalance.capital-exceeds-account");
        finding.Message.Should().Contain("125000").And.Contain("25000");

        Plan(50_000m).Diagnostics.Should().NotContain(item => item.Code == "rebalance.capital-exceeds-account");
    }

    [Fact]
    public void MissingPrice_LeavesTheSymbolUnsizedAndOutOfEveryTotal()
    {
        var plan = Plan(25_000m, prices: [new("AAPL", 200m), new("MSFT", 400m)]);

        var xom = plan.Lines.Single(line => line.Symbol == "XOM");
        xom.Status.Should().Be(SleeveRebalanceLineStatus.Unpriced);
        (xom.Price, xom.TargetQuantity, xom.ProposedQuantity).Should().Be((null, null, null));
        xom.Contributions.Single().DesiredNotional.Should().Be(10_000m);
        xom.Contributions.Single().DesiredQuantity.Should().BeNull();
        plan.IsComplete.Should().BeFalse();
        plan.Funding.BuyNotional.Should().Be(10_000m, "only the AAPL purchase was sized");
        plan.Diagnostics.Should().Contain(item => item.Code == "rebalance.price-missing" && item.Symbol == "XOM");
    }

    [Fact]
    public void PricesOlderThanThePolicyAllows_UndatedOrFromTheFuture_AreNotUsed()
    {
        var plan = Plan(25_000m,
            prices: [new("AAPL", 200m, T0.AddSeconds(-30)), new("MSFT", 400m, T0.AddSeconds(-120)), new("XOM", 100m)],
            policy: new(MaximumPriceAgeSeconds: 60), asOf: T0);

        plan.Lines.Select(line => line.Status).Should().Equal(
            SleeveRebalanceLineStatus.Proposed, SleeveRebalanceLineStatus.StalePrice, SleeveRebalanceLineStatus.StalePrice);
        plan.Lines[1].ProposedQuantity.Should().BeNull();

        var future = Plan(25_000m, prices: [new("AAPL", 200m, T0.AddSeconds(5)), new("MSFT", 400m, T0), new("XOM", 100m, T0)],
            policy: new(MaximumPriceAgeSeconds: 60), asOf: T0);
        future.Lines[0].Status.Should().Be(SleeveRebalanceLineStatus.StalePrice);
    }

    [Fact]
    public void HoldingNoSleeveTargets_IsLeftAloneUnlessThePolicySellsIt()
    {
        SleeveRebalanceHolding[] holdings = [.. Held, new("IBM", 10m)];
        SleeveRebalancePrice[] prices = [.. Marks, new("IBM", 150m)];

        var left = Plan(25_000m, holdings: holdings, prices: prices).Lines.Single(line => line.Symbol == "IBM");
        (left.Status, left.ProposedQuantity, left.TargetQuantity).Should().Be((SleeveRebalanceLineStatus.OutsideTargets, null, null));

        var sold = Plan(25_000m, holdings: holdings, prices: prices, policy: new(UntargetedHoldings: SleeveRebalanceUntargetedTreatment.Sell))
            .Lines.Single(line => line.Symbol == "IBM");
        (sold.Status, sold.Side, sold.ProposedQuantity, sold.TargetQuantity).Should().Be((SleeveRebalanceLineStatus.Proposed, SleeveRebalanceSide.Sell, 10m, 0m));
    }

    [Fact]
    public void DifferenceUnderTheMinimumTrade_IsLeftOut()
    {
        var plan = Plan(25_000m, policy: new(MinimumTradeNotional: 10_000.01m));

        plan.Lines.Should().OnlyContain(line => line.Status == SleeveRebalanceLineStatus.BelowMinimum && line.ProposedQuantity == null);
        plan.TradedNotional.Should().Be(0m);
        plan.Funding.Status.Should().Be(SleeveRebalanceFundingStatus.NothingToFund);
    }

    [Fact]
    public void HoldingsAlreadyAtTarget_ProposeNothing()
    {
        var plan = Plan(25_000m, holdings: [new("AAPL", 350m), new("MSFT", 75m), new("XOM", 100m)]);

        plan.Lines.Should().OnlyContain(line => line.Status == SleeveRebalanceLineStatus.NoChange);
        plan.Funding.Status.Should().Be(SleeveRebalanceFundingStatus.NothingToFund);
    }

    [Fact]
    public void SamePlanTwice_GivesTheSameResult()
    {
        var first = Plan(10_030m, policy: new(CostBasisPoints: 10m));
        var second = Plan(10_030m, policy: new(CostBasisPoints: 10m));

        second.Lines.Should().BeEquivalentTo(first.Lines, options => options.WithStrictOrdering());
        second.Funding.Should().Be(first.Funding);
    }

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public void InvalidInputs_AreRefusedNotGuessed(string because, SleeveRebalancePlanRequest request)
    {
        var act = () => SleeveTargetRebalancePlanner.Plan(request);

        act.Should().Throw<ArgumentException>(because);
    }

    public static TheoryData<string, SleeveRebalancePlanRequest> InvalidRequests()
    {
        SleeveRebalancePlanRequest With(
            SleeveTargetBook[]? books = null, decimal? cash = 1_000m, decimal? buyingPower = null,
            SleeveRebalancePrice[]? prices = null, SleeveRebalanceWorkingOrder[]? working = null,
            SleeveRebalanceHolding[]? holdings = null, SleeveRebalancePolicy? policy = null) =>
            new("acct-1", "USD", cash, buyingPower, null, books ?? Books, holdings ?? Held, prices ?? Marks, working, policy);

        return new()
        {
            { "weights above 100% need financing", With(books: [new("a", 1_000m, [new("AAPL", 0.7m), new("MSFT", 0.4m)])]) },
            { "a short needs the policy to allow it", With(books: [new("a", 1_000m, [new("AAPL", -0.1m)])]) },
            { "a sleeve appears twice", With(books: [new("a", 1_000m, []), new("a", 2_000m, [])]) },
            { "a symbol is targeted twice in one sleeve", With(books: [new("a", 1_000m, [new("AAPL", 0.1m), new("aapl ", 0.1m)])]) },
            { "no sleeves", With(books: []) },
            { "negative capital", With(books: [new("a", -1m, [])]) },
            { "a price of zero is not a price", With(prices: [new("AAPL", 0m)]) },
            { "a symbol priced twice", With(prices: [new("AAPL", 1m), new("AAPL", 2m)]) },
            { "a symbol held twice", With(holdings: [new("AAPL", 1m), new("AAPL", 2m)]) },
            { "a working order counted twice", With(working: [new("o", "AAPL", SleeveRebalanceSide.Buy, 1m), new("o", "AAPL", SleeveRebalanceSide.Buy, 1m)]) },
            { "a working order with nothing remaining", With(working: [new("o", "AAPL", SleeveRebalanceSide.Buy, 0m)]) },
            { "negative settled cash", With(cash: -1m) },
            { "negative buying power", With(buyingPower: -1m) },
            { "a price age limit with no as-of time", With(policy: new(MaximumPriceAgeSeconds: 60)) },
            { "a symbol weight limit above 1", With(policy: new(MaximumSymbolWeight: 1.5m)) },
            { "cost above 10,000 bp", With(policy: new(CostBasisPoints: 10_001m)) },
        };
    }

    private static SleeveRebalancePlan Plan(
        decimal? settledCash,
        decimal? buyingPower = null,
        SleeveRebalanceHolding[]? holdings = null,
        SleeveRebalancePrice[]? prices = null,
        SleeveRebalanceWorkingOrder[]? working = null,
        SleeveRebalancePolicy? policy = null,
        DateTimeOffset? asOf = null) =>
        SleeveTargetRebalancePlanner.Plan(new("acct-1", "USD", settledCash, buyingPower, asOf, Books, holdings ?? Held, prices ?? Marks, working, policy));
}
