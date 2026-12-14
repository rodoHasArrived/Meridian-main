using FluentAssertions;
using Meridian.Backtesting.Interop;
using Meridian.Backtesting.Sdk;
using Xunit;
using static Meridian.Backtesting.Tests.Interop.EngineScenarioFixtures;

namespace Meridian.Backtesting.Tests.Interop;

/// <summary>
/// Good-til-cancelled stop-market and stop-limit orders across the reference calculation, the native
/// engine and the reconciler, on <see cref="SyntheticEngineScenarios.StopMarketLadder"/> and
/// <see cref="SyntheticEngineScenarios.StopLimitLadder"/>. Expected values are worked out by hand.
/// </summary>
public sealed class StopOrderInteropTests
{
    private static readonly EngineScenario StopMarketLadder = SyntheticEngineScenarios.StopMarketLadder();
    private static readonly EngineScenario StopLimitLadder = SyntheticEngineScenarios.StopLimitLadder();

    // Market buy 300 at the next-bar midpoint 100.80: −30,243 including the $3 fee; every stop is 100 shares, $1 fee.
    [Theory]
    // 100,000 − 30,243 − (10,120 + 1) − (10,250 + 1) + (9,950 − 1)
    [InlineData(StopFillConventions.TouchAtStopGapAtOpen, 101.20, 102.50, 99.50, 59_334)]
    // 100,000 − 30,243 − (10,080 + 1) − (10,265 + 1) + (10,045 − 1)
    [InlineData(StopFillConventions.TouchTriggerBarMidpoint, 100.80, 102.65, 100.45, 59_454)]
    public void Reference_StopMarketLadderMatchesHandCalculation(string convention, decimal buy101, decimal buy102, decimal sell99, decimal cash)
    {
        var result = ReferenceScenarioCalculator.Calculate(StopMarketLadder, BarFillConventions.NextBarOpenCloseMidpoint,
            stopMarketFillConvention: convention);

        result.Status.Should().Be(EngineRunStatus.Completed);
        var byStop = result.Fills.Where(f => f.OrderType == ScenarioOrderType.StopMarket).ToDictionary(f => f.StopPrice!.Value);
        byStop[101.20m].Should().Match<NormalizedFill>(f => f.Price == buy101 && f.EventTimeUtc == StopMarketLadder.Bars[1].CloseTimeUtc);
        byStop[102.00m].Should().Match<NormalizedFill>(f => f.Price == buy102 && f.EventTimeUtc == StopMarketLadder.Bars[4].CloseTimeUtc);
        byStop[99.50m].Should().Match<NormalizedFill>(f => f.Price == sell99 && f.EventTimeUtc == StopMarketLadder.Bars[3].CloseTimeUtc);
        result.EndingCash["USD"].Should().Be(cash);
        result.Positions["SYNTH"].Should().Be(400m);
    }

    [Theory]
    // 100,000 − 30,243 − (10,140 + 1) + (9,970 − 1): buy fills on bar 2, sell on bar 3.
    [InlineData(StopFillConventions.StrictTriggerCloseInsideLimitThenTradeThrough, 101.40, 2, 99.70, 3, 69_585)]
    // 100,000 − 30,243 − (10,120 + 1) + (9,980 − 1): both fill on bar 1 at the worst in-range price.
    [InlineData(StopFillConventions.TouchTriggerWorstInLimitThenOpenOrTradeThrough, 101.20, 1, 99.80, 1, 69_615)]
    // Same prices as LEAN but both on bar 1.
    [InlineData(StopFillConventions.TouchTriggerThenTouchAtLimit, 101.40, 1, 99.70, 1, 69_585)]
    public void Reference_StopLimitLadderMatchesHandCalculation(string convention, decimal buyPrice, int buyBar, decimal sellPrice, int sellBar,
        decimal cash)
    {
        var result = ReferenceScenarioCalculator.Calculate(StopLimitLadder, BarFillConventions.NextBarOpenCloseMidpoint,
            stopLimitFillConvention: convention);

        result.Status.Should().Be(EngineRunStatus.Completed);
        var buy = result.Fills.Single(f => f.OrderType == ScenarioOrderType.StopLimit && f.Side == ScenarioOrderSide.Buy);
        var sell = result.Fills.Single(f => f.OrderType == ScenarioOrderType.StopLimit && f.Side == ScenarioOrderSide.Sell);
        (buy.Price, buy.EventTimeUtc).Should().Be((buyPrice, StopLimitLadder.Bars[buyBar].CloseTimeUtc));
        (sell.Price, sell.EventTimeUtc).Should().Be((sellPrice, StopLimitLadder.Bars[sellBar].CloseTimeUtc));
        result.EndingCash["USD"].Should().Be(cash);
        result.EffectiveAssumptions[EngineAssumptionKeys.StopLimitFillConvention].Should().Be(convention);
    }

    [Fact]
    public void Reference_RefusesStopScenariosWithoutNamedStopConventions()
    {
        ReferenceScenarioCalculator.Calculate(StopMarketLadder, BarFillConventions.NextBarOpenCloseMidpoint)
            .Unsupported.Should().ContainSingle(u => u.Contains("stop-market convention"));
        ReferenceScenarioCalculator.Calculate(StopLimitLadder, BarFillConventions.NextBarOpenCloseMidpoint,
                stopMarketFillConvention: StopFillConventions.TouchAtStopGapAtOpen)
            .Unsupported.Should().ContainSingle(u => u.Contains("stop-limit convention"));
    }

    [Theory]
    [InlineData(FillConservatism.Conservative)]
    [InlineData(FillConservatism.Optimistic)]
    public async Task NativeEngine_BothStopLaddersAgreeExactlyWithTheExpectationForItsDeclaredConventions(FillConservatism conservatism)
    {
        foreach (var scenario in new[] { StopMarketLadder, StopLimitLadder })
        {
            var native = await NativeScenarioRunner.RunAsync(scenario, conservatism);
            native.Status.Should().Be(EngineRunStatus.Completed, string.Join("; ", native.Errors.Concat(native.Unsupported)));

            var reference = ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.NextBarOpenCloseMidpoint,
                stopMarketFillConvention: scenario.HasStopMarketOrders ? NativeScenarioRunner.StopMarketConventionFor(conservatism) : null,
                stopLimitFillConvention: scenario.HasStopLimitOrders ? NativeScenarioRunner.StopLimitConventionFor(conservatism) : null);
            var reconciliation = CrossEngineReconciler.Reconcile(reference, native);

            reconciliation.Agrees.Should().BeTrue($"{scenario.ScenarioId} {conservatism}: {string.Join("; ", reconciliation.Discrepancies)}");
        }
    }

    [Fact]
    public async Task NativeConservative_VersusLeanStopLimit_EveryDifferenceIsAttributedToTheStopLimitConvention()
    {
        var native = await NativeScenarioRunner.RunAsync(StopLimitLadder);
        var lean = ReferenceScenarioCalculator.Calculate(StopLimitLadder, BarFillConventions.NextBarOpenCloseMidpoint,
            stopLimitFillConvention: StopFillConventions.StrictTriggerCloseInsideLimitThenTradeThrough);

        var reconciliation = CrossEngineReconciler.Reconcile(native, lean);

        reconciliation.Unexplained.Should().BeEmpty();
        reconciliation.Discrepancies.Where(d => d.Category is EngineDiscrepancyCategory.FillPrice or EngineDiscrepancyCategory.FillTime)
            .Should().HaveCount(4).And.OnlyContain(d => d.AttributedTo == EngineAssumptionKeys.StopLimitFillConvention);
        reconciliation.Discrepancies.Single(d => d.Category == EngineDiscrepancyCategory.EndingCash).Difference.Should().Be(-30m);
    }

    [Fact]
    public void Reconciler_StopMarketFillAtTheSameDeclaredConventionButADifferentPrice_IsUnexplained()
    {
        var reference = ReferenceScenarioCalculator.Calculate(StopMarketLadder, BarFillConventions.NextBarOpenCloseMidpoint,
            stopMarketFillConvention: StopFillConventions.TouchAtStopGapAtOpen);
        // An engine that filled the gapped 102.00 stop at the stop instead of the 102.50 open.
        var drifted = reference with
        {
            Fills = reference.Fills.Select(f => f.StopPrice == 102.00m ? f with { Price = 102.00m } : f).ToList(),
            EndingCash = new Dictionary<string, decimal> { ["USD"] = reference.EndingCash["USD"] + 50m }
        };

        var reconciliation = CrossEngineReconciler.Reconcile(reference, drifted);

        reconciliation.Unexplained.Select(d => d.Category).Should().BeEquivalentTo(
            [EngineDiscrepancyCategory.FillPrice, EngineDiscrepancyCategory.EndingCash]);
        reconciliation.Unexplained[0].Subject.Should().Contain("stop-market buy stop 102");
    }

    [Fact]
    public void Validation_RefusesStopsAlreadyThroughTheMarket_MissingOrOffGridStops_AndStopsOnOtherOrderTypes()
    {
        Problems(new ScheduledOrder(0, ScenarioOrderSide.Buy, 10m, ScenarioOrderType.StopMarket, StopPrice: 100.50m))
            .Should().ContainSingle(p => p.Contains("already through the submission close"));
        Problems(new ScheduledOrder(0, ScenarioOrderSide.Buy, 10m, ScenarioOrderType.StopMarket))
            .Should().ContainSingle(p => p.Contains("needs a positive stop price"));
        Problems(new ScheduledOrder(0, ScenarioOrderSide.Buy, 10m, ScenarioOrderType.StopMarket, StopPrice: 101.005m))
            .Should().ContainSingle(p => p.Contains("price grid"));
        Problems(new ScheduledOrder(0, ScenarioOrderSide.Buy, 10m, ScenarioOrderType.StopLimit, StopPrice: 101.00m))
            .Should().ContainSingle(p => p.Contains("needs a positive limit price"));
        Problems(new ScheduledOrder(0, ScenarioOrderSide.Buy, 10m, StopPrice: 101.00m))
            .Should().ContainSingle(p => p.Contains("cannot carry a stop price"));
        Problems(new ScheduledOrder(0, ScenarioOrderSide.Buy, 10m, ScenarioOrderType.StopMarket, 101.50m, 101.00m))
            .Should().ContainSingle(p => p.Contains("cannot carry a limit price"));

        StopMarketLadder.Validate().Should().BeEmpty();
        StopLimitLadder.Validate().Should().BeEmpty();

        static IReadOnlyList<string> Problems(ScheduledOrder order) => (RoundTrip() with { Orders = [order] }).Validate();
    }

    [Fact]
    public void Validation_AStopBuyIsNotInventoryForALaterSell()
    {
        var scenario = RoundTrip() with
        {
            Orders =
            [
                new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.StopMarket, StopPrice: 101.00m),
                new ScheduledOrder(2, ScenarioOrderSide.Sell, 100m)
            ]
        };

        scenario.Validate().Should().ContainSingle(p => p.Contains("sell short"));
    }

    [Fact]
    public void ScenarioHash_ChangesWithTheStop_AndScenariosWithoutStopsKeepTheirHash()
    {
        var moved = StopMarketLadder with
        {
            Orders = StopMarketLadder.Orders.Select(o => o.StopPrice == 102.00m ? o with { StopPrice = 102.10m } : o).ToList()
        };

        moved.ContentHash().Should().NotBe(StopMarketLadder.ContentHash());
        // Pinned before stop support: the limit ladder's hash, as printed by batch 2's CLI run.
        SyntheticEngineScenarios.LimitLadder().ContentHash().Should().StartWith("11052d40ba878e89");
    }

    [Fact]
    public async Task NativeEngine_AStopThatNeverTriggersFillsNothingAndSaysSo()
    {
        var scenario = RoundTrip() with
        {
            Orders = [new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.StopMarket, StopPrice: 110.00m)]
        };

        var native = await NativeScenarioRunner.RunAsync(scenario);
        var reference = ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.NextBarOpenCloseMidpoint,
            stopMarketFillConvention: StopFillConventions.TouchAtStopGapAtOpen);

        native.Fills.Should().BeEmpty();
        native.Warnings.Should().Contain(w => w.Contains("stop 110") && w.Contains("filled 0 of 100"));
        reference.Warnings.Should().ContainSingle(w => w.Contains("still working"));
        native.EndingCash["USD"].Should().Be(100_000m);
    }

    [Fact]
    public async Task CrossEngineCheck_StopLimitLadderWithoutNautilus_ReportsEachCharacterisedFamily()
    {
        var report = await CrossEngineCheck.RunAsync(StopLimitLadder, nautilus: null, TimeProvider.System);

        report.Entries.Single().AgainstReference!.Agrees.Should().BeTrue();
        // NautilusTrader has no characterised stop-limit rule, so it is not offered as a family here.
        report.StopConventionSensitivity.Select(o => o.Family.Name)
            .Should().Equal("quantconnect-lean", "meridian-conservative", "meridian-optimistic");
        report.LimitConventionSensitivity.Should().BeEmpty();

        var directory = Path.Combine(Path.GetTempPath(), $"meridian-stop-evidence-{Guid.NewGuid():N}");
        try
        {
            var written = await CrossEngineCheck.WriteEvidenceAsync(report, directory);
            written.Select(Path.GetFileName).Should().Contain("stop-convention-sensitivity.json");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
