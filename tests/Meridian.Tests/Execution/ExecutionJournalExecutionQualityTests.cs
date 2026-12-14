using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;

namespace Meridian.Tests.Execution;

/// <summary>
/// Each order's fills are measured against the quote retained when it was dispatched. Expected
/// figures are worked by hand in the comments from the prices each test writes.
/// </summary>
public sealed class ExecutionJournalExecutionQualityTests
{
    private const string Scope = "paper";
    private static readonly Guid Account = Guid.Parse("8c6b0029-9422-4961-ad61-a0ab6cbb242d");
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-11-10T15:00:00Z");
    private static string Root() => Path.Combine(Path.GetTempPath(), "Meridian.Tests", "execution-quality", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Buy_FilledAboveItsReferenceInTwoParts_IsACostWeightedByQuantity()
    {
        await using var journal = new ExecutionJournal(Root());
        await DispatchAsync(journal, "buy", OrderSide.Buy, 10m, reference: 100m, strategy: "trend", referenceAgeSeconds: 2);
        // Cumulative reports: 4 at 100.50, then 6 more at 101.00.
        await FillAsync(journal, "buy", OrderSide.Buy, cumulative: 4m, price: 100.50m, commission: 0.40m, seconds: 1, final: false);
        await FillAsync(journal, "buy", OrderSide.Buy, cumulative: 10m, price: 101.00m, commission: 0.60m, seconds: 5);

        var quality = await journal.ExecutionQualityAsync(Account, scope: Scope);

        var order = quality.Orders.Should().ContainSingle().Subject;
        order.Coverage.Should().Be(JournalExecutionQualityCoverage.Measured);
        // (100.50 - 100) x 4 + (101.00 - 100) x 6 = 2 + 6 = 8, over 100 x 10 = 1,000: 80 bp.
        order.PriceShortfall.Should().Be(8m);
        order.PriceShortfallBasisPoints.Should().Be(80m);
        // (4 x 100.50 + 6 x 101.00) / 10 = 1,008 / 10.
        order.AverageFillPrice.Should().Be(100.80m);
        order.Commissions.Should().Be(1.00m);
        order.Fees.Should().Be(0m);
        order.UnfilledQuantity.Should().Be(0m);
        order.ReferenceAgeSeconds.Should().Be(2);
        order.SecondsToFirstFill.Should().Be(1);
        order.SecondsToLastFill.Should().Be(5);
        quality.Method.Should().Contain("quote retained when it was dispatched");
    }

    [Fact]
    public async Task Sell_FilledAboveItsReference_IsAnImprovementAndOffsetsACostInTheStrategyTotal()
    {
        await using var journal = new ExecutionJournal(Root());
        await DispatchAsync(journal, "buy", OrderSide.Buy, 10m, reference: 100m, strategy: "trend");
        await FillAsync(journal, "buy", OrderSide.Buy, 10m, 100.80m, 1m, 1);
        await DispatchAsync(journal, "sell", OrderSide.Sell, 10m, reference: 50m, strategy: "trend", symbol: "QQQ", seconds: 10);
        await FillAsync(journal, "sell", OrderSide.Sell, 10m, 50.10m, 1m, 11, symbol: "QQQ");

        var quality = await journal.ExecutionQualityAsync(Account, scope: Scope);

        // A sell 0.10 above its reference on 10 shares is 1.00 better: a shortfall of -1.00, or
        // -1 / (50 x 10) = -20 bp.
        quality.Orders.Single(order => order.OrderId == "sell").Should().BeEquivalentTo(new { PriceShortfall = -1.00m, PriceShortfallBasisPoints = -20m });
        // The buy cost 0.80 x 10 = 8. Together 8 - 1 = 7 over 1,000 + 500 = 1,500: 46.67 bp.
        var trend = quality.ByStrategy.Should().ContainSingle().Subject;
        trend.Should().BeEquivalentTo(new JournalExecutionQualityGroup("trend", 2, 2, 1_500m, 7m, 46.67m, 2m, 0m));
        quality.Total.Should().BeEquivalentTo(trend with { Key = null });
        quality.BySymbol.Select(group => (group.Key, group.PriceShortfall)).Should().Equal(("QQQ", -1.00m), ("SPY", 8m));
    }

    [Fact]
    public async Task OrdersThatCannotBeMeasured_AreListedWithTheReasonAndLeftOutOfTheTotals()
    {
        await using var journal = new ExecutionJournal(Root());
        await DispatchAsync(journal, "measured", OrderSide.Buy, 10m, reference: 100m, strategy: "trend");
        await FillAsync(journal, "measured", OrderSide.Buy, 10m, 100.10m, 1m, 1);
        await DispatchAsync(journal, "no-reference", OrderSide.Buy, 10m, reference: null, strategy: "trend", seconds: 10);
        await FillAsync(journal, "no-reference", OrderSide.Buy, 10m, 200m, 1m, 11);
        await DispatchAsync(journal, "other-instrument", OrderSide.Buy, 1m, reference: 100m, strategy: "trend", seconds: 20, assetClass: null);
        await FillAsync(journal, "other-instrument", OrderSide.Buy, 1m, 150m, 1m, 21);
        await DispatchAsync(journal, "unpriced", OrderSide.Buy, 5m, reference: 100m, strategy: "trend", seconds: 30);
        await FillAsync(journal, "unpriced", OrderSide.Buy, 5m, price: null, commission: 1m, seconds: 31);
        await DispatchAsync(journal, "working", OrderSide.Buy, 5m, reference: 100m, strategy: "trend", seconds: 40);

        var quality = await journal.ExecutionQualityAsync(Account, scope: Scope);

        quality.Orders.ToDictionary(order => order.OrderId, order => order.Coverage).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["measured"] = JournalExecutionQualityCoverage.Measured,
            ["no-reference"] = JournalExecutionQualityCoverage.NoReference,
            ["other-instrument"] = JournalExecutionQualityCoverage.UnsupportedInstrument,
            ["unpriced"] = JournalExecutionQualityCoverage.FillsIncomplete,
            ["working"] = JournalExecutionQualityCoverage.Unfilled
        });
        quality.Orders.Where(order => order.Coverage != JournalExecutionQualityCoverage.Measured)
            .Should().OnlyContain(order => order.PriceShortfall == null && order.PriceShortfallBasisPoints == null);
        quality.Orders.Single(order => order.OrderId == "working").UnfilledQuantity.Should().Be(5m);
        // Only the measured order's 0.10 x 10 = 1.00 over 1,000 counts: the 200 and 150 fills
        // that have no usable reference must not reach the total. Four orders filled; one measured.
        quality.Total.Should().BeEquivalentTo(new JournalExecutionQualityGroup(null, 4, 1, 1_000m, 1m, 10m, 1m, 0m));

        // The account-wide slippage figure stays all-or-nothing, as before.
        (await journal.SummaryAsync(Account, scope: Scope)).Slippage.Should().BeNull();
    }

    [Fact]
    public async Task PartialFillThenCancel_KeepsTheFilledPartMeasuredAndReportsTheRest()
    {
        await using var journal = new ExecutionJournal(Root());
        await DispatchAsync(journal, "partial", OrderSide.Sell, 10m, reference: 100m, strategy: "trend");
        await FillAsync(journal, "partial", OrderSide.Sell, cumulative: 4m, price: 99.50m, commission: 0.40m, seconds: 1, final: false);
        await journal.AppendAsync(new(1, "cancel:partial", Scope, Account, "partial", "Cancelled", At.AddSeconds(3), Report: new()
        {
            OrderId = "partial",
            Symbol = "SPY",
            Side = OrderSide.Sell,
            OrderQuantity = 10m,
            FilledQuantity = 4m,
            OrderStatus = OrderStatus.Cancelled,
            ReportType = ExecutionReportType.Cancelled,
            Timestamp = At.AddSeconds(3)
        }));

        var order = (await journal.ExecutionQualityAsync(Account, scope: Scope)).Orders.Should().ContainSingle().Subject;

        // Sold 4 at 0.50 under the reference: 2.00 worse, over 100 x 4 = 400: 50 bp.
        order.Should().BeEquivalentTo(new
        {
            Coverage = JournalExecutionQualityCoverage.Measured,
            FilledQuantity = 4m,
            UnfilledQuantity = 6m,
            PriceShortfall = 2.00m,
            PriceShortfallBasisPoints = 50m,
            Commissions = 0.40m
        });
    }

    [Fact]
    public async Task QuoteOlderThanAdmissionAccepts_OrObservedAfterDispatch_IsNotMeasured()
    {
        await using var journal = new ExecutionJournal(Root());
        await DispatchAsync(journal, "fresh", OrderSide.Buy, 1m, reference: 100m, strategy: "trend", referenceAgeSeconds: 30);
        await FillAsync(journal, "fresh", OrderSide.Buy, 1m, 101m, 0m, 1);
        await DispatchAsync(journal, "stale", OrderSide.Buy, 1m, reference: 100m, strategy: "trend", seconds: 10, referenceAgeSeconds: 31);
        await FillAsync(journal, "stale", OrderSide.Buy, 1m, 150m, 0m, 11);
        await DispatchAsync(journal, "later", OrderSide.Buy, 1m, reference: 100m, strategy: "trend", seconds: 20, referenceAgeSeconds: -1);
        await FillAsync(journal, "later", OrderSide.Buy, 1m, 150m, 0m, 21);

        var quality = await journal.ExecutionQualityAsync(Account, scope: Scope);

        quality.Orders.ToDictionary(order => order.OrderId, order => order.Coverage).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["fresh"] = JournalExecutionQualityCoverage.Measured,
            ["stale"] = JournalExecutionQualityCoverage.StaleReference,
            ["later"] = JournalExecutionQualityCoverage.StaleReference
        });
        // Only the 1.00 paid over a quote 30 seconds old counts; the two 50.00 gaps do not.
        quality.Total.PriceShortfall.Should().Be(1m);
        quality.Orders.Single(order => order.OrderId == "stale").Should().BeEquivalentTo(new { ReferenceAgeSeconds = 31d, PriceShortfall = (decimal?)null });
    }

    [Fact]
    public async Task QuantityFilledWithoutAPrice_IsNotPricedAtALaterIncrementsPrice()
    {
        // 5 fill with no price, then 5 more at 102. The first 5 did not trade at 102.
        await using var increments = new ExecutionJournal(Root());
        await DispatchAsync(increments, "buy", OrderSide.Buy, 10m, reference: 100m, strategy: "trend");
        await FillAsync(increments, "buy", OrderSide.Buy, cumulative: 5m, price: null, commission: 0m, seconds: 1, final: false);
        await FillAsync(increments, "buy", OrderSide.Buy, cumulative: 10m, price: 102m, commission: 0m, seconds: 2);

        var unpriced = (await increments.ExecutionQualityAsync(Account, scope: Scope)).Orders.Single();
        unpriced.Coverage.Should().Be(JournalExecutionQualityCoverage.FillsIncomplete);
        unpriced.PriceShortfall.Should().BeNull();
        (await increments.SummaryAsync(Account, scope: Scope)).Commissions.Should().BeNull("the account's economics are incomplete");

        // The same reports where the second carries the average of all 10: 101 for 10 shares
        // recovers the value of the unpriced 5, so the order cost (101 - 100) x 10 = 10.
        await using var average = new ExecutionJournal(Root());
        await DispatchAsync(average, "buy", OrderSide.Buy, 10m, reference: 100m, strategy: "trend");
        await FillAsync(average, "buy", OrderSide.Buy, cumulative: 5m, price: null, commission: 0m, seconds: 1, final: false);
        await FillAsync(average, "buy", OrderSide.Buy, cumulative: 10m, price: 101m, commission: 0m, seconds: 2, cumulativeAverage: true);

        (await average.ExecutionQualityAsync(Account, scope: Scope)).Orders.Single()
            .Should().BeEquivalentTo(new { Coverage = JournalExecutionQualityCoverage.Measured, PriceShortfall = 10m, PriceShortfallBasisPoints = 100m });
    }

    [Fact]
    public async Task ReplayedFill_IsCountedOnce()
    {
        var root = Root();
        await using (var journal = new ExecutionJournal(root))
        {
            await DispatchAsync(journal, "buy", OrderSide.Buy, 10m, reference: 100m, strategy: "trend");
            await FillAsync(journal, "buy", OrderSide.Buy, 10m, 100.50m, 1m, 1);
            await FillAsync(journal, "buy", OrderSide.Buy, 10m, 100.50m, 1m, 1);
        }

        await using var replay = new ExecutionJournal(root);
        var order = (await replay.ExecutionQualityAsync(Account, scope: Scope)).Orders.Should().ContainSingle().Subject;

        order.PriceShortfall.Should().Be(5m);
        order.Commissions.Should().Be(1m);
    }

    [Fact]
    public async Task Window_PlacesAnOrderWhereItWasDispatched_AndScopeAndAccountKeepOthersOut()
    {
        await using var journal = new ExecutionJournal(Root());
        await DispatchAsync(journal, "early", OrderSide.Buy, 1m, reference: 100m, strategy: "trend");
        await FillAsync(journal, "early", OrderSide.Buy, 1m, 101m, 0m, 1);
        await DispatchAsync(journal, "late", OrderSide.Buy, 1m, reference: 100m, strategy: "trend", seconds: 100);
        await FillAsync(journal, "late", OrderSide.Buy, 1m, 102m, 0m, 101);
        // Dispatched before the window and filled inside it: it belongs to the earlier window only.
        await DispatchAsync(journal, "slow", OrderSide.Buy, 1m, reference: 100m, strategy: "trend", seconds: 40);
        await FillAsync(journal, "slow", OrderSide.Buy, 1m, 110m, 0m, 120);
        await DispatchAsync(journal, "elsewhere", OrderSide.Buy, 1m, reference: 100m, strategy: "trend", scope: "live");
        await journal.AppendAsync(new(1, "refused", Scope, Account, "refused", "Rejected", At, Request: Request("refused", OrderSide.Buy, 1m, "trend", "SPY")));

        var window = await journal.ExecutionQualityAsync(Account, scope: Scope, from: At.AddSeconds(50), to: At.AddSeconds(200));
        var all = await journal.ExecutionQualityAsync(Account, scope: Scope);

        window.Orders.Select(order => order.OrderId).Should().Equal("late");
        window.Total.PriceShortfall.Should().Be(2m);
        all.Orders.Select(order => order.OrderId).Should().Equal("slow", "late", "early");
        var before = await journal.ExecutionQualityAsync(Account, scope: Scope, to: At.AddSeconds(50));
        before.Orders.Select(order => order.OrderId).Should().Equal("slow", "early");
        // 1 + 10 before the boundary and 2 after it make the 13 of the whole: nothing twice.
        (before.Total.PriceShortfall + window.Total.PriceShortfall).Should().Be(all.Total.PriceShortfall).And.Be(13m);
        (await journal.ExecutionQualityAsync(Guid.NewGuid(), scope: Scope)).Orders.Should().BeEmpty();
        (await journal.ExecutionQualityAsync(Guid.NewGuid(), scope: Scope)).Total
            .Should().BeEquivalentTo(new JournalExecutionQualityGroup(null, 0, 0, 0m, null, null, null, null));
    }

    [Fact]
    public async Task CostBudget_WeightsOnlyCompleteAttemptsAndIncludesEachIncrementOnce()
    {
        await using var journal = new ExecutionJournal(Root());
        await DispatchAsync(journal, "buy", OrderSide.Buy, 10m, 100m, "trend");
        await FillAsync(journal, "buy", OrderSide.Buy, 4m, 100.50m, .40m, 1, final: false, fees: .01m, slippage: .09m);
        await FillAsync(journal, "buy", OrderSide.Buy, 10m, 101m, .60m, 2, fees: .02m, slippage: .13m);
        await DispatchAsync(journal, "sell", OrderSide.Sell, 10m, 200m, "trend", symbol: "ABC");
        await FillAsync(journal, "sell", OrderSide.Sell, 2m, 201m, .20m, 4, final: false, symbol: "ABC", slippage: .05m);
        await DispatchAsync(journal, "unknown", OrderSide.Buy, 1m, 100m, "trend");
        await FillAsync(journal, "unknown", OrderSide.Buy, 1m, 150m, 1m, 5);
        await DispatchAsync(journal, "unfilled", OrderSide.Buy, 80m, 100m, "trend");

        var quality = await journal.ExecutionQualityAsync(Account, scope: Scope, budgetBasisPoints: 50m);

        quality.Total.MeasuredOrders.Should().Be(3);
        quality.Total.ReferenceValue.Should().Be(1_500m);
        quality.Total.PriceShortfall.Should().Be(56m);
        // Covered buys cost 8 + 1.25, sales save 2 less .25 in charges. The 8 unsold
        // shares and the buy without reported slippage have no budget or cost assigned.
        quality.Total.Cost.Should().BeEquivalentTo(new
        {
            CoveredOrders = 2,
            ReferenceValue = 1_400m,
            PriceShortfall = 6m,
            Commissions = 1.20m,
            Fees = .03m,
            SlippageCost = .27m,
            TotalCost = 7.50m,
            TotalCostBasisPoints = 53.57m,
            BudgetAmount = 7m,
            ExcessCost = .50m
        });
        quality.ByStrategy.Single().Cost.Should().Be(quality.Total.Cost);
        quality.BySymbol.Single(group => group.Key == "ABC").Cost!.ExcessCost.Should().Be(-3.75m);
        quality.Orders.Single(row => row.OrderId == "buy").NetFillCashFlow.Should().Be(-1_009.25m);
        quality.Orders.Single(row => row.OrderId == "sell").NetFillCashFlow.Should().Be(401.75m);
        var unknown = quality.Orders.Single(row => row.OrderId == "unknown");
        unknown.CostCoverage.Should().Be("charges-incomplete");
        unknown.Cost.Should().BeNull();
        unknown.NetFillCashFlow.Should().BeNull();
        var unfilled = quality.Orders.Single(row => row.OrderId == "unfilled");
        unfilled.Cost.Should().BeNull();
        unfilled.NetFillCashFlow.Should().BeNull();
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(30, true)]
    [InlineData(31, false)]
    public async Task DispatchQuote_UsesSameAgePolicyForFifoWindowAndBudgetButDoesNotChangeCash(int age, bool usable)
    {
        await using var journal = new ExecutionJournal(Root());
        await DispatchAsync(journal, "buy", OrderSide.Buy, 1m, 100m, "trend", referenceAgeSeconds: age);
        await FillAsync(journal, "buy", OrderSide.Buy, 1m, 101m, 0m, 1, slippage: 0m);
        var quality = await journal.ExecutionQualityAsync(Account, scope: Scope, budgetBasisPoints: 0m);
        var summary = await journal.SummaryAsync(Account, scope: Scope);
        summary.NetFillCashFlow.Should().Be(-101m);
        summary.Slippage.Should().Be(usable ? 1m : null);
        (quality.Total.Cost?.ExcessCost).Should().Be(usable ? 1m : null);
        (quality.Total.Cost is not null).Should().Be(usable);
        quality.Orders.Single().NetFillCashFlow.Should().Be(-101m);
        summary.CashReconciliation.Should().BeNull("no opening checkpoint proves a flat book");
    }

    [Fact]
    public async Task CumulativeRecovery_RestoresPriceWithoutInventingMissingCharges()
    {
        await using var journal = new ExecutionJournal(Root());
        await DispatchAsync(journal, "buy", OrderSide.Buy, 10m, 100m, "trend");
        await FillAsync(journal, "buy", OrderSide.Buy, 4m, null, .40m, 1, final: false, slippage: .1m);
        await FillAsync(journal, "buy", OrderSide.Buy, 10m, 101m, .60m, 2, cumulativeAverage: true, slippage: .2m);

        var quality = await journal.ExecutionQualityAsync(Account, scope: Scope, budgetBasisPoints: 50m);
        quality.Total.PriceShortfall.Should().Be(10m);
        quality.Total.Cost.Should().BeNull("the last execution's charges do not cover all ten shares");
        var summary = await journal.SummaryAsync(Account, scope: Scope);
        summary.NetFillCashFlow.Should().BeNull();
        summary.Commissions.Should().BeNull();
    }

    [Fact]
    public async Task NonDispatchQuote_DoesNotFillInMissingBenchmark()
    {
        await using var journal = new ExecutionJournal(Root());
        await DispatchAsync(journal, "buy", OrderSide.Buy, 1m, null, "trend");
        await journal.AppendAsync(new(1, "later", Scope, Account, "buy", "Observation", At.AddSeconds(1),
            Reference: new(1m, At, "late correction")));
        await FillAsync(journal, "buy", OrderSide.Buy, 1m, 101m, 0m, 2, slippage: 0m);

        var quality = await journal.ExecutionQualityAsync(Account, scope: Scope, budgetBasisPoints: 0m);
        quality.Orders.Single().Coverage.Should().Be(JournalExecutionQualityCoverage.NoReference);
        quality.Total.Cost.Should().BeNull();
        (await journal.SummaryAsync(Account, scope: Scope)).Slippage.Should().BeNull();
    }

    [Fact]
    public async Task UnsupportedMultipliers_DoNotCreateDollarCostsOrCash()
    {
        await using var journal = new ExecutionJournal(Root());
        await DispatchAsync(journal, "future", OrderSide.Buy, 1m, 100m, "trend", assetClass: "FUTURE");
        await FillAsync(journal, "future", OrderSide.Buy, 1m, 101m, 0m, 1, slippage: 0m);

        var quality = await journal.ExecutionQualityAsync(Account, scope: Scope, budgetBasisPoints: 0m);
        quality.Total.Cost.Should().BeNull();
        quality.Orders.Single().NetFillCashFlow.Should().BeNull();
        (await journal.SummaryAsync(Account, scope: Scope)).NetFillCashFlow.Should().BeNull();
    }

    [Fact]
    public async Task SameInstantAcrossAttempts_FifoFollowsRetainedFillOrderInsteadOfDispatchOrder()
    {
        await using var journal = new ExecutionJournal(Root())
        { OpeningEvidenceSource = (_, _) => new(true, true, At.AddSeconds(-1), "flat") };
        await DispatchAsync(journal, "first", OrderSide.Buy, 1m, 100m, "first");
        await DispatchAsync(journal, "second", OrderSide.Buy, 1m, 120m, "second");
        await FillAsync(journal, "second", OrderSide.Buy, 1m, 120m, 0m, 1, slippage: 0m);
        await FillAsync(journal, "first", OrderSide.Buy, 1m, 100m, 0m, 1, slippage: 0m);
        await DispatchAsync(journal, "exit", OrderSide.Sell, 1m, 130m, "exit", seconds: 2);
        await FillAsync(journal, "exit", OrderSide.Sell, 1m, 130m, 0m, 3, slippage: 0m);

        var summary = await journal.SummaryAsync(Account, scope: Scope);
        summary.NetRealizedPnl.Should().Be(10m);
        summary.Attributions!.Single().StrategyId.Should().Be("second");
        summary.CashReconciliation!.ClosingBasis.Should().Be(100m);
        summary.CashReconciliation.Residual.Should().Be(0m);
    }

    [Fact]
    public async Task SameInstantWithinAttempt_ReversedCumulativeReportsKeepBothChargesAndCorrectOpenBasis()
    {
        await using var journal = new ExecutionJournal(Root())
        { OpeningEvidenceSource = (_, _) => new(true, true, At.AddSeconds(-1), "flat") };
        await DispatchAsync(journal, "buy", OrderSide.Buy, 10m, 100m, "trend");
        await FillAsync(journal, "buy", OrderSide.Buy, 10m, 101m, .6m, 1, slippage: 0m);
        await FillAsync(journal, "buy", OrderSide.Buy, 4m, 100.50m, .4m, 1, final: false, slippage: 0m);
        var buy = (await journal.ExecutionQualityAsync(Account, scope: Scope)).Total;
        buy.Cost!.TotalCost.Should().Be(9m);
        buy.Cost.BudgetAmount.Should().BeNull();
        buy.Cost.ExcessCost.Should().BeNull();
        await DispatchAsync(journal, "exit", OrderSide.Sell, 4m, 102m, "exit", seconds: 2);
        await FillAsync(journal, "exit", OrderSide.Sell, 4m, 102m, 0m, 3, slippage: 0m);
        var summary = await journal.SummaryAsync(Account, scope: Scope);
        summary.NetRealizedPnl.Should().Be(5.60m);
        summary.CashReconciliation!.ClosingBasis.Should().Be(606m);
    }

    [Fact]
    public async Task EmptyPeriod_HasNoMeasuredCostsOrClaimOfCoverage()
    {
        await using var journal = new ExecutionJournal(Root())
        { OpeningEvidenceSource = (_, _) => new(true, true, At.AddSeconds(-1), "flat") };
        await DispatchAsync(journal, "buy", OrderSide.Buy, 1m, 100m, "trend");
        await FillAsync(journal, "buy", OrderSide.Buy, 1m, 101m, 0m, 1, slippage: 0m);
        var result = await journal.SummaryAsync(Account, scope: Scope, to: At.AddSeconds(1));
        result.Fills.Should().Be(0);
        result.Coverage.Should().Be("incomplete");
        result.Commissions.Should().BeNull();
        result.Fees.Should().BeNull();
        result.Slippage.Should().BeNull();
        result.NetRealizedPnl.Should().BeNull();
        result.CashReconciliation.Should().BeNull();
    }

    [Theory]
    [InlineData("US_EQUITY")]
    [InlineData("equity")]
    public async Task EquityDispatch_RecognizedReportCodesPreserveThePriceAndCostBasis(string assetClass)
    {
        await using var journal = new ExecutionJournal(Root());
        await DispatchAsync(journal, "buy", OrderSide.Buy, 1m, 100m, "trend");
        await FillAsync(journal, "buy", OrderSide.Buy, 1m, 101m, 0m, 1, slippage: .25m, assetClass: assetClass);
        var row = (await journal.ExecutionQualityAsync(Account, scope: Scope)).Orders.Single();
        row.Cost!.TotalCost.Should().Be(1.25m);
        (await journal.SummaryAsync(Account, scope: Scope)).NetFillCashFlow.Should().Be(-101.25m);
    }

    [Theory]
    [InlineData(100, "us_equity")]
    [InlineData(1, "us_option")]
    public async Task EquityDispatch_WithContradictoryBookedTerms_WithholdsBothMeasurements(int multiplier, string assetClass)
    {
        await using var journal = new ExecutionJournal(Root())
        { OpeningEvidenceSource = (_, _) => new(true, true, At.AddSeconds(-1), "flat") };
        await DispatchAsync(journal, "buy", OrderSide.Buy, 1m, 100m, "trend");
        await FillAsync(journal, "buy", OrderSide.Buy, 1m, 101m, 0m, 1, slippage: 0m, multiplier: multiplier, assetClass: assetClass);
        var row = (await journal.ExecutionQualityAsync(Account, scope: Scope)).Orders.Single();
        row.Coverage.Should().Be(JournalExecutionQualityCoverage.UnsupportedInstrument);
        row.Cost.Should().BeNull();
        row.NetFillCashFlow.Should().BeNull();
        var result = await journal.SummaryAsync(Account, scope: Scope);
        result.NetFillCashFlow.Should().BeNull();
        result.NetRealizedPnl.Should().BeNull();
        result.CashReconciliation.Should().BeNull();
    }

    private static OrderRequest Request(string id, OrderSide side, decimal quantity, string? strategy, string symbol) => new()
    { ClientOrderId = id, FundAccountId = Account, Symbol = symbol, Side = side, Type = OrderType.Market, Quantity = quantity, StrategyId = strategy };

    private static Task DispatchAsync(ExecutionJournal journal, string id, OrderSide side, decimal quantity, decimal? reference,
        string? strategy, string symbol = "SPY", int seconds = 0, int referenceAgeSeconds = 0, string scope = Scope,
        string? assetClass = "USD_US_EQUITY") =>
        journal.AppendAsync(new(1, $"dispatch:{id}", scope, Account, id, "Dispatch", At.AddSeconds(seconds),
            Request: Request(id, side, quantity, strategy, symbol),
            Reference: reference is { } price ? new(price, At.AddSeconds(seconds - referenceAgeSeconds), "test quote") : null,
            ReportingAssetClass: assetClass));

    private static Task FillAsync(ExecutionJournal journal, string id, OrderSide side, decimal cumulative, decimal? price,
        decimal commission, int seconds, bool final = true, string symbol = "SPY", bool cumulativeAverage = false,
        decimal? fees = 0m, decimal? slippage = null, decimal? multiplier = null, string? assetClass = null) =>
        journal.AppendAsync(new(1, $"fill:{id}:{cumulative}", Scope, Account, id, "Fill", At.AddSeconds(seconds), Report: new()
        {
            OrderId = id,
            Symbol = symbol,
            Side = side,
            FilledQuantity = cumulative,
            FillPrice = price,
            FillPriceIsCumulativeAverage = cumulativeAverage,
            Commission = commission,
            Fees = fees,
            SlippageCost = slippage,
            BookedMoneyMultiplier = multiplier,
            AssetClass = assetClass,
            OrderStatus = final ? OrderStatus.Filled : OrderStatus.PartiallyFilled,
            ReportType = final ? ExecutionReportType.Fill : ExecutionReportType.PartialFill,
            Timestamp = At.AddSeconds(seconds)
        }));
}
