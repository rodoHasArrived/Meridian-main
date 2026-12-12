using FluentAssertions;
using Meridian.Backtesting.Interop;
using Meridian.Backtesting.Sdk;
using Xunit;

namespace Meridian.Backtesting.Tests.Interop;

/// <summary>
/// Bar-liquidity conventions across the independent reference, Meridian's native participation cap
/// and NautilusTrader's L1 bar execution. Expected numbers are worked by hand in the comments; all
/// bars are synthetic.
/// </summary>
public sealed class BarLiquidityInteropTests
{
    private static EngineScenario Thin => SyntheticEngineScenarios.ThinLiquidity();

    private static ScenarioBar Bar(int day, decimal open, decimal high, decimal low, decimal close, long volume)
    {
        var session = new DateOnly(2026, 3, 2).AddDays(day);
        return new ScenarioBar(session, new DateTimeOffset(session.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero),
            open, high, low, close, volume);
    }

    // Cases taken from running nautilus_trader 1.231.0 (market buy 600 on a 100.00 close) and from
    // compute_bar_quarter_sizes: the close print carries volume - 3 * quarter, at least one unit.
    [Theory]
    [InlineData(1_000L, 250L, 250L)]
    [InlineData(1_001L, 250L, 251L)]
    [InlineData(1_003L, 250L, 253L)]
    [InlineData(7L, 1L, 4L)]
    [InlineData(3L, 1L, 1L)]
    [InlineData(0L, 1L, 1L)]
    public void QuarterPrintSizes_MatchNautilusTraderBarDecomposition(long volume, long quarter, long close)
        => BarLiquidityConventions.QuarterPrintSizes(volume).Should().Be((quarter, close));

    [Fact]
    public void LastPrintSize_FollowsThePrintsTheEngineActuallyEmits()
    {
        var bars = new[]
        {
            Bar(0, 100.00m, 101.00m, 99.00m, 100.00m, 1_001), // close differs from the low: close print, 251
            Bar(1, 100.00m, 100.00m, 100.00m, 100.00m, 2_000), // flat at the previous price: nothing emitted, keeps 251
            Bar(2, 101.00m, 101.00m, 101.00m, 101.00m, 2_000), // flat at a new price: open print only, 500
            Bar(3, 100.00m, 101.00m, 99.00m, 99.00m, 1_000)    // closes at its low: low print, 250
        };

        BarLiquidityConventions.LastPrintSizes(bars).Should().Equal(251, 251, 500, 250);
    }

    [Fact]
    public void Reference_UnderNautilusLastPrintRule_SplitsOversizedMarketOrdersOneTickThrough()
    {
        var result = ReferenceScenarioCalculator.Calculate(Thin, BarFillConventions.SubmissionBarClose,
            barLiquidityConvention: BarLiquidityConventions.LastPrintSizeThenOneTickThrough);

        result.Status.Should().Be(EngineRunStatus.Completed);
        result.Fills.Select(f => (f.SubmittedBarIndex, f.Side, f.Quantity, f.Price)).Should().Equal(
            (0, ScenarioOrderSide.Buy, 503m, 100.40m),
            (0, ScenarioOrderSide.Buy, 297m, 100.41m),
            (0, ScenarioOrderSide.Buy, 200m, 100.40m), // each order sees the whole print; no shared depletion
            (2, ScenarioOrderSide.Sell, 450m, 100.90m),
            (2, ScenarioOrderSide.Sell, 150m, 100.89m));
        // 200,000 − (503×100.40 + 297×100.41 + 200×100.40) − 10.00 + (450×100.90 + 150×100.89) − 6.00
        result.EndingCash["USD"].Should().Be(160_119.53m);
        result.Positions["SYNTH"].Should().Be(400m);
        result.EffectiveAssumptions[EngineAssumptionKeys.BarLiquidityConvention].Should().Be(BarLiquidityConventions.LastPrintSizeThenOneTickThrough);
    }

    [Fact]
    public void Reference_UnderParticipationCap_SharesOneCapPerBar_AndLetsRemaindersExpire()
    {
        var result = ReferenceScenarioCalculator.Calculate(Thin, BarFillConventions.NextBarOpenCloseMidpoint,
            barLiquidityConvention: BarLiquidityConventions.NextBarParticipationCapRemainderExpires, participationRate: 0.10m);

        result.Status.Should().Be(EngineRunStatus.Completed);
        // floor(1,200 × 0.10) = 120 shared by both buys on bar 1: buy A takes all of it and buy B
        // fills nothing; floor(900 × 0.10) = 90 on bar 3.
        result.Fills.Select(f => (f.SubmittedBarIndex, f.Side, f.Quantity, f.Price)).Should().Equal(
            (0, ScenarioOrderSide.Buy, 120m, 100.75m),
            (2, ScenarioOrderSide.Sell, 90m, 100.70m));
        // 200,000 − 120×100.75 − 1.20 + 90×100.70 − 0.90
        result.EndingCash["USD"].Should().Be(196_970.90m);
        result.Positions["SYNTH"].Should().Be(30m);
        result.Warnings.Should().HaveCount(3).And.OnlyContain(w => w.Contains("remainder expires"));
        result.EffectiveAssumptions[EngineAssumptionKeys.ParticipationRate].Should().Be("0.1");
    }

    [Fact]
    public async Task NativeEngine_WithParticipationCap_MatchesTheIndependentExpectationExactly()
    {
        var native = await NativeScenarioRunner.RunAsync(Thin, FillConservatism.Conservative, 0.10m);
        var reference = ReferenceScenarioCalculator.Calculate(Thin, BarFillConventions.NextBarOpenCloseMidpoint,
            barLiquidityConvention: BarLiquidityConventions.NextBarParticipationCapRemainderExpires, participationRate: 0.10m);

        native.Status.Should().Be(EngineRunStatus.Completed, string.Join("; ", native.Errors.Concat(native.Unsupported)));
        native.EffectiveAssumptions[EngineAssumptionKeys.BarLiquidityConvention].Should().Be(BarLiquidityConventions.NextBarParticipationCapRemainderExpires);
        native.EffectiveAssumptions[EngineAssumptionKeys.ParticipationRate].Should().Be("0.1");
        var check = CrossEngineReconciler.Reconcile(reference, native);
        check.Agrees.Should().BeTrue(string.Join("; ", check.Discrepancies.Select(d => $"{d.Category} {d.Subject} {d.Left} vs {d.Right}")));
        native.Warnings.Count(w => w.Contains("participation cap")).Should().Be(3);
    }

    [Fact]
    public async Task NativeEngine_Uncapped_DeclaresUnlimitedLiquidityOnlyForOversizedOrders()
    {
        var thin = await NativeScenarioRunner.RunAsync(Thin);
        var roundTrip = await NativeScenarioRunner.RunAsync(SyntheticEngineScenarios.RoundTrip());

        thin.Status.Should().Be(EngineRunStatus.Completed);
        thin.EffectiveAssumptions[EngineAssumptionKeys.BarLiquidityConvention].Should().Be(BarLiquidityConventions.Unlimited);
        CrossEngineReconciler.Reconcile(
            ReferenceScenarioCalculator.Calculate(Thin, BarFillConventions.NextBarOpenCloseMidpoint, barLiquidityConvention: BarLiquidityConventions.Unlimited),
            thin).Agrees.Should().BeTrue();

        // Orders far below a quarter of bar volume: nothing new is declared, so earlier evidence keeps its hashes.
        roundTrip.EffectiveAssumptions.Should().NotContainKey(EngineAssumptionKeys.BarLiquidityConvention);
        roundTrip.EffectiveAssumptions.Should().NotContainKey(EngineAssumptionKeys.ParticipationRate);
        SyntheticEngineScenarios.LimitLadder().HasOrdersAboveQuarterBarVolume.Should().BeFalse();
        Thin.HasOrdersAboveQuarterBarVolume.Should().BeTrue();
    }

    [Fact]
    public async Task CappedVersusUncapped_EveryDifferenceIsAttributedToTheLiquidityAssumption()
    {
        var uncapped = await NativeScenarioRunner.RunAsync(Thin);
        var capped = await NativeScenarioRunner.RunAsync(Thin, FillConservatism.Conservative, 0.10m);

        var comparison = CrossEngineReconciler.Reconcile(uncapped, capped);

        comparison.AssumptionsComparable.Should().BeFalse();
        comparison.Discrepancies.Should().Contain(d => d.Category == EngineDiscrepancyCategory.FillQuantity
            && d.AttributedTo == EngineAssumptionKeys.ParticipationRate);
        comparison.Unexplained.Should().BeEmpty();
    }

    [Fact]
    public void Reference_WithoutALiquidityConvention_CannotExplainALastPrintSplit()
    {
        // What batch 1-3 would have seen: an engine that split an oversized order one tick through
        // compared against a reference that assumed unlimited liquidity. The price difference was
        // real but unexplained; naming the convention is what makes it attributable.
        var undeclared = ReferenceScenarioCalculator.Calculate(Thin, BarFillConventions.SubmissionBarClose);
        var lastPrint = ReferenceScenarioCalculator.Calculate(Thin, BarFillConventions.SubmissionBarClose,
            barLiquidityConvention: BarLiquidityConventions.LastPrintSizeThenOneTickThrough);
        var lastPrintStripped = lastPrint with
        {
            EffectiveAssumptions = lastPrint.EffectiveAssumptions
                .Where(p => p.Key != EngineAssumptionKeys.BarLiquidityConvention)
                .ToDictionary(p => p.Key, p => p.Value)
        };

        CrossEngineReconciler.Reconcile(undeclared, lastPrintStripped).Unexplained
            .Should().Contain(d => d.Category == EngineDiscrepancyCategory.FillPrice);
        CrossEngineReconciler.Reconcile(undeclared, lastPrint).Unexplained.Should().BeEmpty();
    }

    [Fact]
    public void LiquidityTrigger_UsesTheLastPrintAMarketOrderMeets_IncludingOneAFlatBarCarriesOver()
    {
        // Bar 0 (volume 4) ends on a one-share print; bar 1 is flat at the same price, emits nothing
        // and keeps that print, although it reports 1,000,000 volume. A 10-share market buy at bar 1
        // is split by NautilusTrader (1 at the close, 9 one tick higher), so it must be declared.
        var carried = Thin with
        {
            Bars = [Bar(0, 100.00m, 100.00m, 100.00m, 100.00m, 4), Bar(1, 100.00m, 100.00m, 100.00m, 100.00m, 1_000_000), Bar(2, 100.00m, 100.10m, 99.90m, 100.00m, 1_000_000)],
            Orders = [new ScheduledOrder(1, ScenarioOrderSide.Buy, 10m)]
        };
        carried.HasOrdersAboveQuarterBarVolume.Should().BeTrue();
        ReferenceScenarioCalculator.Calculate(carried, BarFillConventions.SubmissionBarClose,
                barLiquidityConvention: BarLiquidityConventions.LastPrintSizeThenOneTickThrough)
            .Fills.Select(f => (f.Quantity, f.Price)).Should().Equal((1m, 100.00m), (9m, 100.01m));

        // A thin bar after a market order's fill bars does not make the order liquidity-sensitive.
        var thinLater = carried with
        {
            Bars = [Bar(0, 100.00m, 100.10m, 99.90m, 100.00m, 100_000), Bar(1, 100.00m, 100.10m, 99.90m, 100.05m, 100_000), Bar(2, 100.00m, 100.10m, 99.90m, 100.00m, 0)],
            Orders = [new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m)]
        };
        thinLater.HasOrdersAboveQuarterBarVolume.Should().BeFalse();
    }

    [Fact]
    public async Task LastPrintRuleDifference_NeverExplainsAQuantityShortfall()
    {
        // The last-print rule moves the remainder's price, never the quantity. A run that filled less
        // than the reference under that rule is a genuine disagreement, not a liquidity effect.
        var reference = ReferenceScenarioCalculator.Calculate(Thin, BarFillConventions.SubmissionBarClose,
            barLiquidityConvention: BarLiquidityConventions.Unlimited);
        var lastPrint = ReferenceScenarioCalculator.Calculate(Thin, BarFillConventions.SubmissionBarClose,
            barLiquidityConvention: BarLiquidityConventions.LastPrintSizeThenOneTickThrough);
        var shortfall = lastPrint with { Fills = lastPrint.Fills.Where(f => f.Price != 100.41m).ToList() };

        CrossEngineReconciler.Reconcile(reference, shortfall).Unexplained
            .Should().Contain(d => d.Category == EngineDiscrepancyCategory.FillQuantity);

        // A participation cap does explain one.
        var capped = await NativeScenarioRunner.RunAsync(Thin, FillConservatism.Conservative, 0.10m);
        var uncapped = await NativeScenarioRunner.RunAsync(Thin);
        CrossEngineReconciler.Reconcile(uncapped, capped).Discrepancies
            .Where(d => d.Category == EngineDiscrepancyCategory.FillQuantity)
            .Should().NotBeEmpty().And.OnlyContain(d => d.AttributedTo == EngineAssumptionKeys.ParticipationRate);
    }

    [Fact]
    public void UncappedReference_KeepsItsEarlierOutcomeWhenSameBarFillsCrossZero()
    {
        // A marketable limit sell fills at bar 0's close under NautilusTrader's limit rule while the
        // market buy fills on bar 1: the position dips below zero between them. Uncapped runs computed
        // this before batch 4 and still do; only liquidity-limited runs refuse short sales.
        var scenario = Thin with
        {
            Bars = [Bar(0, 100.00m, 100.10m, 99.90m, 100.00m, 100_000), Bar(1, 100.00m, 100.10m, 99.90m, 100.05m, 100_000)],
            Orders = [new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m), new ScheduledOrder(0, ScenarioOrderSide.Sell, 100m, ScenarioOrderType.Limit, 99.50m)]
        };

        ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.NextBarOpenCloseMidpoint,
            LimitFillConventions.MarketableAtSubmissionElseTouchAtLimit).Status.Should().Be(EngineRunStatus.Completed);
    }

    [Fact]
    public void Reference_RefusesLiquidityCombinationsItHasNotCharacterised()
    {
        static string Refusal(EngineRunResult result)
        {
            result.Status.Should().Be(EngineRunStatus.Rejected);
            return string.Join(" ", result.Unsupported);
        }

        Refusal(ReferenceScenarioCalculator.Calculate(Thin, BarFillConventions.NextBarOpenCloseMidpoint, barLiquidityConvention: "volume-share"))
            .Should().Contain("Unknown bar liquidity convention");
        Refusal(ReferenceScenarioCalculator.Calculate(Thin, BarFillConventions.NextBarOpenCloseMidpoint, participationRate: 0.1m))
            .Should().Contain("needs the participation-cap");
        Refusal(ReferenceScenarioCalculator.Calculate(Thin, BarFillConventions.NextBarOpenCloseMidpoint,
                barLiquidityConvention: BarLiquidityConventions.NextBarParticipationCapRemainderExpires))
            .Should().Contain("(0, 1]");
        Refusal(ReferenceScenarioCalculator.Calculate(Thin, BarFillConventions.NextBarOpenCloseMidpoint,
                barLiquidityConvention: BarLiquidityConventions.LastPrintSizeThenOneTickThrough))
            .Should().Contain(BarFillConventions.SubmissionBarClose);
        Refusal(ReferenceScenarioCalculator.Calculate(SyntheticEngineScenarios.LimitLadder(), BarFillConventions.NextBarOpenCloseMidpoint,
                LimitFillConventions.TouchAtLimit, barLiquidityConvention: BarLiquidityConventions.NextBarParticipationCapRemainderExpires,
                participationRate: 0.1m))
            .Should().Contain("market orders only");

        var oversizedLimit = Thin with
        {
            Orders = [new ScheduledOrder(0, ScenarioOrderSide.Buy, 800m), new ScheduledOrder(0, ScenarioOrderSide.Sell, 300m, ScenarioOrderType.Limit, 101.50m)]
        };
        Refusal(ReferenceScenarioCalculator.Calculate(oversizedLimit, BarFillConventions.SubmissionBarClose, LimitFillConventions.MarketableAtSubmissionElseTouchAtLimit,
                barLiquidityConvention: BarLiquidityConventions.LastPrintSizeThenOneTickThrough))
            .Should().Contain("not characterised");
        NautilusWorkerClient.UnsupportedFeatures(oversizedLimit).Should().Contain(u => u.Contains("larger than a quarter"));
    }

    [Fact]
    public async Task ACapThatWouldLeaveASellLargerThanTheHolding_IsRefusedBeforeTheEngineRuns()
    {
        // Buy 1,000 at bar 0, sell 1,000 at bar 3: valid uncapped, but a 10% cap fills 120 of the buy on
        // bar 1 (volume 1,200) and 150 of the sell on bar 4 (volume 1,500), which would be 30 short.
        var shortUnderCap = Thin with
        {
            Orders = [new ScheduledOrder(0, ScenarioOrderSide.Buy, 1_000m), new ScheduledOrder(3, ScenarioOrderSide.Sell, 1_000m)]
        };

        var reference = ReferenceScenarioCalculator.Calculate(shortUnderCap, BarFillConventions.NextBarOpenCloseMidpoint,
            barLiquidityConvention: BarLiquidityConventions.NextBarParticipationCapRemainderExpires, participationRate: 0.10m);
        var native = await NativeScenarioRunner.RunAsync(shortUnderCap, FillConservatism.Conservative, 0.10m);

        reference.Status.Should().Be(EngineRunStatus.Rejected);
        reference.Unsupported.Single().Should().Contain("never sell short");
        native.Status.Should().Be(EngineRunStatus.Rejected);
        native.Fills.Should().BeEmpty();
        (await NativeScenarioRunner.RunAsync(Thin, FillConservatism.Conservative, 1.5m)).Status.Should().Be(EngineRunStatus.Rejected);
        (await NativeScenarioRunner.RunAsync(SyntheticEngineScenarios.LimitLadder(), FillConservatism.Conservative, 0.10m)).Unsupported
            .Should().Contain(u => u.Contains("market-order scenarios only"));
    }

    [Fact]
    public async Task CrossEngineCheck_ReportsTheOutcomeUnderEveryLiquidityConvention()
    {
        var report = await CrossEngineCheck.RunAsync(Thin, nautilus: null, TimeProvider.System, FillConservatism.Conservative);

        report.LiquidityConventionSensitivity.Select(o => (o.FillConvention, o.BarLiquidityConvention, o.ParticipationRate, o.Reference.EndingCash["USD"]))
            .Should().Equal(
                // 200,000 − 1,000×100.75 − 10 + 600×100.70 − 6
                (BarFillConventions.NextBarOpenCloseMidpoint, BarLiquidityConventions.Unlimited, (decimal?)null, 159_654m),
                (BarFillConventions.NextBarOpenCloseMidpoint, BarLiquidityConventions.NextBarParticipationCapRemainderExpires, 0.10m, 196_970.90m),
                // 200,000 − 1,000×100.40 − 10 + 600×100.90 − 6
                (BarFillConventions.SubmissionBarClose, BarLiquidityConventions.Unlimited, null, 160_124m),
                (BarFillConventions.SubmissionBarClose, BarLiquidityConventions.LastPrintSizeThenOneTickThrough, null, 160_119.53m));
        report.Entries.Single().AgainstReference!.Agrees.Should().BeTrue();

        var roundTrip = await CrossEngineCheck.RunAsync(SyntheticEngineScenarios.RoundTrip(), nautilus: null, TimeProvider.System);
        roundTrip.LiquidityConventionSensitivity.Should().BeEmpty();
    }

    [Fact]
    public async Task CrossEngineCheck_WritesTheLiquiditySensitivityAsEvidence()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"meridian-liquidity-{Guid.NewGuid():N}");
        try
        {
            var report = await CrossEngineCheck.RunAsync(Thin, nautilus: null, TimeProvider.System, FillConservatism.Conservative, 0.25m);
            var written = await CrossEngineCheck.WriteEvidenceAsync(report, directory);

            var path = written.Should().ContainSingle(p => p.EndsWith("liquidity-convention-sensitivity.json")).Subject;
            var text = await File.ReadAllTextAsync(path);
            text.Should().Contain("\"schema\": \"meridian.liquidity-convention-sensitivity/v1\"")
                .And.Contain("\"participationRate\": \"0.25\"")
                .And.Contain(Thin.ContentHash());
            report.Entries.Single().Result.EffectiveAssumptions[EngineAssumptionKeys.ParticipationRate].Should().Be("0.25");
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task NautilusClient_MapsTheLiquidityModelToAConventionOnlyUnderTheCharacterisedSettings()
    {
        var script = Path.Combine(Path.GetTempPath(), $"nautilus-worker-{Guid.NewGuid():N}.py");
        await File.WriteAllTextAsync(script, "# stand-in");
        try
        {
            async Task<EngineRunResult> Run(string liquidityConsumption)
            {
                var client = new NautilusWorkerClient(new NautilusWorkerOptions
                {
                    PythonExecutable = Environment.ProcessPath!,
                    WorkerScriptPath = script,
                    Timeout = TimeSpan.FromSeconds(5)
                }, new QueuedRunner(ProbeDocument, CompletedDocument(liquidityConsumption)));
                return await client.RunAsync(Thin);
            }

            var characterised = await Run("false");
            var consuming = await Run("true");

            characterised.Status.Should().Be(EngineRunStatus.Completed);
            characterised.EffectiveAssumptions[EngineAssumptionKeys.BarLiquidityConvention].Should().Be(BarLiquidityConventions.LastPrintSizeThenOneTickThrough);
            consuming.EffectiveAssumptions[EngineAssumptionKeys.BarLiquidityConvention].Should().Be("unknown");
            CrossEngineReconciler.Reconcile(characterised, consuming).AssumptionsComparable.Should().BeFalse();
        }
        finally
        {
            File.Delete(script);
        }
    }

    private const string ProbeDocument = """{"schema":"meridian.engine-run-result/v1","status":"available","engine":{"name":"nautilus_trader","version":"1.231.0","adapterVersion":"1.3.0"},"errors":[],"warnings":[],"unsupported":[],"fills":[],"endingCash":{},"positions":[]}""";

    private static string CompletedDocument(string liquidityConsumption)
        => """{"schema":"meridian.engine-run-result/v1","status":"completed","engine":{"name":"nautilus_trader","version":"1.231.0","adapterVersion":"1.3.0"},"errors":[],"warnings":[],"unsupported":[],"fills":[],"endingCash":{"USD":"200000"},"positions":[],"effectiveAssumptions":{"accountType":"CASH","fillTiming":"submitted-on-bar-close-fills-at-close","effectiveFeePerUnit":"0.01","slippageProbability":"0","omsType":"NETTING","barExecution":true,"randomSeed":0,"bookType":"L1_MBP","barLiquidityModel":"l1-bar-last-print-size-then-one-tick-through","barAdaptiveHighLowOrdering":false,"liquidityConsumption":"""
           + liquidityConsumption + "}}";

    private sealed class QueuedRunner(params string[] documents) : IWorkerProcessRunner
    {
        private readonly Queue<string> _documents = new(documents);

        public Task<WorkerProcessOutcome> RunAsync(string executable, IReadOnlyList<string> arguments, string standardInput,
            TimeSpan timeout, CancellationToken ct)
            => Task.FromResult(new WorkerProcessOutcome(true, 0, _documents.Dequeue(), string.Empty, false, null));
    }
}
