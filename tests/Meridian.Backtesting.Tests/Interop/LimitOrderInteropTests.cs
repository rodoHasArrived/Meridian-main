using FluentAssertions;
using Meridian.Backtesting.Interop;
using Meridian.Backtesting.Sdk;
using Xunit;
using static Meridian.Backtesting.Tests.Interop.EngineScenarioFixtures;

namespace Meridian.Backtesting.Tests.Interop;

/// <summary>
/// Good-til-cancelled limit orders across the reference calculation, Meridian's native engine and
/// the reconciler, on the synthetic limit ladder (<see cref="SyntheticEngineScenarios.LimitLadder"/>).
/// Expected values are worked out by hand from the bars; see the ladder's documentation table.
/// </summary>
public sealed class LimitOrderInteropTests
{
    private static readonly EngineScenario Ladder = SyntheticEngineScenarios.LimitLadder();

    /// <summary>(limit price, filled on bar, fill price) for limits A, B, C, D in that order.</summary>
    public static IEnumerable<object[]> LadderExpectations =>
    [
        // Market buy 300 fills on bar 1 at (100.70 + 100.90) / 2 = 100.80 under the next-bar midpoint.
        // Cash = 100,000 − 300 × 100.80 − 3 − (A + 1) − (B + 1) + (C − 1) + (D − 1), each limit 100 shares.
        [LimitFillConventions.TradeThroughGapAtOpen, new[] { 1, 3, 4, 4 }, new[] { 100.60m, 99.80m, 102.50m, 102.50m }, 70_213m],
        [LimitFillConventions.OpenAtOrThroughElseTradeThrough, new[] { 1, 3, 2, 4 }, new[] { 100.60m, 99.80m, 101.50m, 102.50m }, 70_113m],
        [LimitFillConventions.TouchAtLimit, new[] { 1, 1, 2, 4 }, new[] { 100.60m, 99.80m, 101.50m, 102.00m }, 70_063m],
        [LimitFillConventions.MarketableAtSubmissionElseTouchAtLimit, new[] { 0, 1, 2, 4 }, new[] { 100.50m, 99.80m, 101.50m, 102.00m }, 70_073m]
    ];

    [Theory]
    [MemberData(nameof(LadderExpectations))]
    public void Reference_LadderMatchesHandCalculationForEachConvention(string convention, int[] fillBars, decimal[] fillPrices, decimal cash)
    {
        var result = ReferenceScenarioCalculator.Calculate(Ladder, BarFillConventions.NextBarOpenCloseMidpoint, convention);

        result.Status.Should().Be(EngineRunStatus.Completed);
        var limits = Ladder.Orders.Where(o => o.Type == ScenarioOrderType.Limit).Select(o => o.LimitPrice!.Value).ToArray();
        var byLimit = result.Fills.Where(f => f.OrderType == ScenarioOrderType.Limit).ToDictionary(f => f.LimitPrice!.Value);
        for (var i = 0; i < limits.Length; i++)
        {
            byLimit[limits[i]].Price.Should().Be(fillPrices[i], $"limit {limits[i]} under {convention}");
            byLimit[limits[i]].EventTimeUtc.Should().Be(Ladder.Bars[fillBars[i]].CloseTimeUtc, $"limit {limits[i]} under {convention}");
        }

        result.Fills.Single(f => f.OrderType == ScenarioOrderType.Market).Price.Should().Be(100.80m);
        result.EndingCash["USD"].Should().Be(cash);
        result.Positions["SYNTH"].Should().Be(300m);
        result.EffectiveAssumptions[EngineAssumptionKeys.LimitFillConvention].Should().Be(convention);
    }

    [Fact]
    public void Reference_RefusesALimitScenarioWithoutANamedLimitConvention()
    {
        var result = ReferenceScenarioCalculator.Calculate(Ladder, BarFillConventions.NextBarOpenCloseMidpoint);

        result.Status.Should().Be(EngineRunStatus.Rejected);
        result.Unsupported.Single().Should().Contain("name a limit fill convention");
    }

    [Fact]
    public void Reference_LeavesALimitThatNeverTradesUnfilledAndSaysSo()
    {
        var scenario = RoundTrip() with
        {
            Orders = [new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.Limit, 95.00m)]
        };

        foreach (var convention in LimitFillConventions.All)
        {
            var result = ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.NextBarOpenCloseMidpoint, convention);

            result.Fills.Should().BeEmpty(convention);
            result.EndingCash["USD"].Should().Be(100_000m, "an unfilled order moves no cash");
            result.Warnings.Should().ContainSingle(w => w.Contains("still working")).Which.Should().Contain("95");
        }
    }

    [Theory]
    [InlineData(FillConservatism.Conservative, LimitFillConventions.OpenAtOrThroughElseTradeThrough)]
    [InlineData(FillConservatism.Optimistic, LimitFillConventions.TouchAtLimit)]
    public async Task NativeEngine_LimitLadderAgreesExactlyWithTheExpectationForItsDeclaredConvention(
        FillConservatism conservatism, string expectedConvention)
    {
        var native = await NativeScenarioRunner.RunAsync(Ladder, conservatism);

        native.Status.Should().Be(EngineRunStatus.Completed, string.Join("; ", native.Errors.Concat(native.Unsupported)));
        native.EffectiveAssumptions[EngineAssumptionKeys.LimitFillConvention].Should().Be(expectedConvention);
        var reference = ReferenceScenarioCalculator.Calculate(Ladder, BarFillConventions.NextBarOpenCloseMidpoint, expectedConvention);
        var reconciliation = CrossEngineReconciler.Reconcile(reference, native);

        reconciliation.Agrees.Should().BeTrue(string.Join("; ", reconciliation.Discrepancies));
        native.Fills.Where(f => f.OrderType == ScenarioOrderType.Limit)
            .Should().OnlyContain(f => LimitFillConventions.IsMarketable(f.Side, f.LimitPrice!.Value, f.Price), "price protection");
    }

    [Fact]
    public async Task NativeConservative_VersusLeanRule_DiffersOnlyWhereTheConventionsDo_AndEveryDifferenceIsAttributed()
    {
        var native = await NativeScenarioRunner.RunAsync(Ladder);
        var lean = ReferenceScenarioCalculator.Calculate(Ladder, BarFillConventions.NextBarOpenCloseMidpoint, LimitFillConventions.TradeThroughGapAtOpen);

        var reconciliation = CrossEngineReconciler.Reconcile(native, lean);

        reconciliation.Unexplained.Should().BeEmpty();
        // Only the sell @ 101.50 differs: bar 2 opens exactly at the limit (Meridian fills at the open),
        // LEAN needs a trade-through and fills on bar 4's gap at the 102.50 open.
        var fillDifferences = reconciliation.Discrepancies
            .Where(d => d.Category is EngineDiscrepancyCategory.FillPrice or EngineDiscrepancyCategory.FillTime).ToList();
        fillDifferences.Should().HaveCount(2).And.OnlyContain(d => d.Subject.Contains("sell @ 101.5")
            && d.AttributedTo == EngineAssumptionKeys.LimitFillConvention);
        reconciliation.Discrepancies.Single(d => d.Category == EngineDiscrepancyCategory.EndingCash).Difference.Should().Be(100m);
    }

    [Fact]
    public async Task NativeEngine_ReportsALimitStillWorkingAtTheEnd_AndFillsNothingForIt()
    {
        var scenario = RoundTrip() with
        {
            Orders = [new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.Limit, 95.00m)]
        };

        var native = await NativeScenarioRunner.RunAsync(scenario);

        native.Status.Should().Be(EngineRunStatus.Completed);
        native.Fills.Should().BeEmpty();
        native.EndingCash["USD"].Should().Be(100_000m);
        native.Warnings.Should().Contain(w => w.Contains("filled 0 of 100"));
    }

    [Fact]
    public void Reconciler_LimitPriceDifferenceUnderTheSameDeclaredConvention_IsUnexplained()
    {
        var reference = ReferenceScenarioCalculator.Calculate(Ladder, BarFillConventions.NextBarOpenCloseMidpoint,
            LimitFillConventions.OpenAtOrThroughElseTradeThrough);
        // Same declared assumptions, but the engine filled the 102.00 sell at the limit instead of the gap open.
        var drifted = reference with
        {
            Fills = reference.Fills.Select(f => f.LimitPrice == 102.00m ? f with { Price = 102.00m } : f).ToList(),
            EndingCash = new Dictionary<string, decimal> { ["USD"] = reference.EndingCash["USD"] - 50m }
        };

        var reconciliation = CrossEngineReconciler.Reconcile(reference, drifted);

        reconciliation.AssumptionsComparable.Should().BeTrue();
        reconciliation.Unexplained.Select(d => d.Category).Should().BeEquivalentTo(
            [EngineDiscrepancyCategory.FillPrice, EngineDiscrepancyCategory.EndingCash]);
    }

    [Fact]
    public void Reconciler_ARunThatDoesNotDeclareALimitConvention_IsNeverPresumedToAgree()
    {
        var reference = ReferenceScenarioCalculator.Calculate(Ladder, BarFillConventions.NextBarOpenCloseMidpoint,
            LimitFillConventions.TouchAtLimit);
        var silent = reference with
        {
            EffectiveAssumptions = reference.EffectiveAssumptions
                .Where(p => p.Key != EngineAssumptionKeys.LimitFillConvention)
                .ToDictionary(p => p.Key, p => p.Value)
        };

        var reconciliation = CrossEngineReconciler.Reconcile(reference, silent);

        reconciliation.AssumptionsComparable.Should().BeFalse();
        reconciliation.Agrees.Should().BeFalse();
        reconciliation.Discrepancies.Should().ContainSingle(d => d.Category == EngineDiscrepancyCategory.AssumptionMismatch)
            .Which.Right.Should().Be("(not declared)");
    }

    [Fact]
    public async Task MarketOnlyScenarios_DoNotDeclareOrCompareALimitConvention()
    {
        var native = await NativeScenarioRunner.RunAsync(RoundTrip());
        var reference = ReferenceScenarioCalculator.Calculate(RoundTrip(), BarFillConventions.NextBarOpenCloseMidpoint);

        native.EffectiveAssumptions.Should().NotContainKey(EngineAssumptionKeys.LimitFillConvention);
        reference.EffectiveAssumptions.Should().NotContainKey(EngineAssumptionKeys.LimitFillConvention);
        CrossEngineReconciler.Reconcile(reference, native).Agrees.Should().BeTrue();
    }

    [Fact]
    public void Validation_RejectsLimitPricesAndBarsOffThePriceGrid_AndMarketOrdersCarryingALimit()
    {
        var offGridLimit = Ladder with
        {
            Orders = [new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.Limit, 100.605m)]
        };
        var offGridBar = RoundTrip() with { Bars = [Bar(0, 100.001m, 101m, 99m, 100.5m), .. RoundTrip().Bars.Skip(1)] };
        var marketWithLimit = RoundTrip() with { Orders = [new ScheduledOrder(0, ScenarioOrderSide.Buy, 10m, ScenarioOrderType.Market, 100m)] };

        offGridLimit.Validate().Should().ContainSingle(p => p.Contains("price grid"));
        offGridBar.Validate().Should().ContainSingle(p => p.Contains("decimal places"));
        marketWithLimit.Validate().Should().ContainSingle(p => p.Contains("cannot carry a limit price"));
    }

    [Fact]
    public void Validation_ALimitBuyIsNotInventoryForALaterSell()
    {
        // If the limit buy never fills, the sell would open a short position in a cash account.
        var scenario = RoundTrip() with
        {
            Orders =
            [
                new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.Limit, 100.00m),
                new ScheduledOrder(2, ScenarioOrderSide.Sell, 100m)
            ]
        };

        scenario.Validate().Should().ContainSingle(p => p.Contains("sell short") && p.Contains("only market buys"));
        Ladder.Validate().Should().BeEmpty();
    }

    [Fact]
    public void ResultHash_DistinguishesWhichLimitOrderFilled()
    {
        var a = ReferenceScenarioCalculator.Calculate(Ladder, BarFillConventions.NextBarOpenCloseMidpoint, LimitFillConventions.TouchAtLimit);
        var b = a with { Fills = a.Fills.Select(f => f.LimitPrice == 99.80m ? f with { LimitPrice = 99.70m } : f).ToList() };

        a.ContentHash().Should().NotBe(b.ContentHash());
    }

    [Fact]
    public async Task Manifests_UnderDifferentLimitConventions_AreDifferentExperiments()
    {
        var conservative = await NativeScenarioRunner.RunAsync(Ladder, FillConservatism.Conservative);
        var optimistic = await NativeScenarioRunner.RunAsync(Ladder, FillConservatism.Optimistic);
        var at = DateTimeOffset.UnixEpoch;

        var first = EngineRunManifest.Create("a", Ladder, conservative, ExternalComponentCatalog.MeridianNative, "test", at);
        var second = EngineRunManifest.Create("b", Ladder, optimistic, ExternalComponentCatalog.MeridianNative, "test", at);

        first.ReproducibilityKey.Should().NotBe(second.ReproducibilityKey);
        first.ReproducedBy(second).Should().BeFalse();
    }

    [Fact]
    public async Task CrossEngineCheck_WithoutNautilus_ChecksNativeAndReportsEveryLimitConvention()
    {
        var report = await CrossEngineCheck.RunAsync(Ladder, nautilus: null, TimeProvider.System);

        report.Entries.Should().ContainSingle();
        report.Entries[0].AgainstReference!.Agrees.Should().BeTrue();
        report.NativeVersusNautilus.Should().BeNull();
        report.LimitConventionSensitivity.Select(o => o.LimitFillConvention).Should().Equal(LimitFillConventions.All);
        report.LimitConventionSensitivity.Select(o => o.Reference.EndingCash["USD"])
            .Should().OnlyHaveUniqueItems("the ladder is built so each convention gives a different outcome");

        var directory = Path.Combine(Path.GetTempPath(), $"meridian-limit-evidence-{Guid.NewGuid():N}");
        try
        {
            var written = await CrossEngineCheck.WriteEvidenceAsync(report, directory);
            written.Select(Path.GetFileName).Should().Contain("limit-convention-sensitivity.json");
            var json = await File.ReadAllTextAsync(Path.Combine(directory, "limit-convention-sensitivity.json"));
            json.Should().Contain(LimitFillConventions.TradeThroughGapAtOpen).And.Contain(EngineRunResult.Provenance);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
