using FluentAssertions;
using Meridian.Backtesting.Interop;
using Xunit;
using static Meridian.Backtesting.Tests.Interop.EngineScenarioFixtures;

namespace Meridian.Backtesting.Tests.Interop;

/// <summary>
/// Runs the real worker against the real NautilusTrader engine when
/// <c>MERIDIAN_NAUTILUS_PYTHON</c> names a Python with <c>nautilus_trader==1.231.0</c>. Without it
/// these tests return early after asserting the client's explicit unavailable outcome; the run log
/// line says which path executed, so a green result is never mistaken for engine coverage.
/// </summary>
public sealed class NautilusWorkerIntegrationTests
{
    private static string? Python => Environment.GetEnvironmentVariable(NautilusWorkerOptions.PythonEnvironmentVariable);

    private static NautilusWorkerClient Client() => new(new NautilusWorkerOptions
    {
        PythonExecutable = Python ?? "python3",
        WorkerScriptPath = Path.Combine(RepoRoot(), "tools", "interop", "nautilus_worker.py"),
        Timeout = TimeSpan.FromMinutes(3)
    });

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    [Fact]
    public async Task RealEngine_FillsAtSubmissionClose_AndRoundsSubCentPerShareFeeToCurrencyPrecision()
    {
        var scenario = RoundTrip();
        var client = Client();
        var availability = await client.ProbeAsync();
        if (Python is null)
        {
            Console.WriteLine($"[nautilus-integration] {NautilusWorkerOptions.PythonEnvironmentVariable} not set; real-engine path NOT exercised.");
            if (!availability.IsAvailable)
                (await client.RunAsync(scenario)).Status.Should().Be(EngineRunStatus.Unavailable);
            return;
        }

        availability.IsAvailable.Should().BeTrue(availability.Detail);
        var nautilus = await client.RunAsync(scenario);
        nautilus.Status.Should().Be(EngineRunStatus.Completed, string.Join("; ", nautilus.Errors.Concat(nautilus.Unsupported)));
        Console.WriteLine($"[nautilus-integration] real engine {nautilus.Engine} exercised.");

        var reference = ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.SubmissionBarClose);
        var reconciliation = CrossEngineReconciler.Reconcile(reference, nautilus);

        // Prices, quantities and timing agree with the independent expectation for this convention.
        nautilus.Fills.Select(f => (f.SubmittedBarIndex, f.Side, f.Quantity, f.Price))
            .Should().Equal(reference.Fills.Select(f => (f.SubmittedBarIndex, f.Side, f.Quantity, f.Price)));
        nautilus.Positions.Should().BeEmpty();
        // NautilusTrader holds the $0.005 per-share rate in a USD Money (2 decimals), so it charges $0.01.
        nautilus.EffectiveAssumptions[EngineAssumptionKeys.FeePerUnit].Should().Be("0.01");
        nautilus.Warnings.Should().Contain(w => w.Contains("rounded"));
        nautilus.EndingCash["USD"].Should().Be(100_188m);
        reconciliation.Unexplained.Should().BeEmpty();
        reconciliation.Discrepancies.Where(d => d.Category == EngineDiscrepancyCategory.Fee)
            .Should().HaveCount(2).And.OnlyContain(d => d.AttributedTo == EngineAssumptionKeys.FeePerUnit);
    }

    [Fact]
    public async Task RealEngine_WithMatchingAssumptions_AgreesExactly_AndReproducesByteForByte()
    {
        if (Python is null)
        {
            Console.WriteLine($"[nautilus-integration] {NautilusWorkerOptions.PythonEnvironmentVariable} not set; real-engine path NOT exercised.");
            return;
        }

        var scenario = RoundTrip(perUnitCommission: 0.01m);
        var first = await Client().RunAsync(scenario);
        var second = await Client().RunAsync(scenario);
        var reference = ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.SubmissionBarClose);

        CrossEngineReconciler.Reconcile(reference, first).Agrees.Should().BeTrue();
        var recordedAt = DateTimeOffset.UnixEpoch;
        EngineRunManifest.Create("a", scenario, first, ExternalComponentCatalog.NautilusTrader, "test", recordedAt)
            .ReproducedBy(EngineRunManifest.Create("b", scenario, second, ExternalComponentCatalog.NautilusTrader, "test", recordedAt))
            .Should().BeTrue();
    }

    [Fact]
    public async Task RealEngine_LimitLadder_MatchesTheObservedConvention_AndIsReproducible()
    {
        var scenario = SyntheticEngineScenarios.LimitLadder();
        if (Python is null)
        {
            Console.WriteLine($"[nautilus-integration] {NautilusWorkerOptions.PythonEnvironmentVariable} not set; real-engine limit path NOT exercised.");
            return;
        }

        var first = await Client().RunAsync(scenario);
        first.Status.Should().Be(EngineRunStatus.Completed, string.Join("; ", first.Errors.Concat(first.Unsupported)));
        Console.WriteLine($"[nautilus-integration] real engine {first.Engine} exercised on the limit ladder.");
        first.EffectiveAssumptions[EngineAssumptionKeys.LimitFillConvention]
            .Should().Be(LimitFillConventions.MarketableAtSubmissionElseTouchAtLimit);

        var reference = ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.SubmissionBarClose,
            LimitFillConventions.MarketableAtSubmissionElseTouchAtLimit);
        var reconciliation = CrossEngineReconciler.Reconcile(reference, first);
        reconciliation.Agrees.Should().BeTrue(string.Join("; ", reconciliation.Discrepancies));
        // 100,000 − (300 × 100.50 + 3) − (100.50 × 100 + 1) − (99.80 × 100 + 1) + (101.50 × 100 − 1) + (102.00 × 100 − 1)
        first.EndingCash["USD"].Should().Be(70_163m);
        first.Positions["SYNTH"].Should().Be(300m);

        var second = await Client().RunAsync(scenario);
        var at = DateTimeOffset.UnixEpoch;
        EngineRunManifest.Create("a", scenario, first, ExternalComponentCatalog.NautilusTrader, "test", at)
            .ReproducedBy(EngineRunManifest.Create("b", scenario, second, ExternalComponentCatalog.NautilusTrader, "test", at))
            .Should().BeTrue();
    }

    [Fact]
    public async Task RealEngine_ThinLiquidity_SplitsOversizedMarketOrdersAsTheLastPrintRuleExpects()
    {
        var scenario = SyntheticEngineScenarios.ThinLiquidity();
        if (Python is null)
        {
            Console.WriteLine($"[nautilus-integration] {NautilusWorkerOptions.PythonEnvironmentVariable} not set; real-engine liquidity path NOT exercised.");
            return;
        }

        var first = await Client().RunAsync(scenario);
        first.Status.Should().Be(EngineRunStatus.Completed, string.Join("; ", first.Errors.Concat(first.Unsupported)));
        Console.WriteLine($"[nautilus-integration] real engine {first.Engine} exercised on thin liquidity.");
        first.EffectiveAssumptions[EngineAssumptionKeys.BarLiquidityConvention]
            .Should().Be(BarLiquidityConventions.LastPrintSizeThenOneTickThrough);

        var reference = ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.SubmissionBarClose,
            barLiquidityConvention: BarLiquidityConventions.LastPrintSizeThenOneTickThrough);
        var reconciliation = CrossEngineReconciler.Reconcile(reference, first);
        reconciliation.Agrees.Should().BeTrue(string.Join("; ", reconciliation.Discrepancies));
        // The engine reports each print as its own fill: 503 + 297 for the 800 buy, 450 + 150 for the sell.
        first.Fills.Select(f => (f.Quantity, f.Price)).Should().BeEquivalentTo(
            new[] { (503m, 100.40m), (297m, 100.41m), (200m, 100.40m), (450m, 100.90m), (150m, 100.89m) });
        first.EndingCash["USD"].Should().Be(160_119.53m);

        // Against the native engine, every difference is attributed to a declared timing or liquidity assumption.
        var native = await NativeScenarioRunner.RunAsync(scenario, Meridian.Backtesting.Sdk.FillConservatism.Conservative, 0.10m);
        var pair = CrossEngineReconciler.Reconcile(native, first);
        pair.Unexplained.Should().BeEmpty(string.Join("; ", pair.Unexplained));
        pair.Discrepancies.Should().Contain(d => d.Category == EngineDiscrepancyCategory.FillQuantity
            && d.AttributedTo == EngineAssumptionKeys.ParticipationRate);

        var second = await Client().RunAsync(scenario);
        var at = DateTimeOffset.UnixEpoch;
        EngineRunManifest.Create("a", scenario, first, ExternalComponentCatalog.NautilusTrader, "test", at)
            .ReproducedBy(EngineRunManifest.Create("b", scenario, second, ExternalComponentCatalog.NautilusTrader, "test", at))
            .Should().BeTrue();
    }

    [Fact]
    public async Task RealEngine_StopMarketLadder_MatchesTheSharedTouchAtStopRule()
    {
        var scenario = SyntheticEngineScenarios.StopMarketLadder();
        if (Python is null)
        {
            Console.WriteLine($"[nautilus-integration] {NautilusWorkerOptions.PythonEnvironmentVariable} not set; real-engine stop path NOT exercised.");
            return;
        }

        var result = await Client().RunAsync(scenario);
        result.Status.Should().Be(EngineRunStatus.Completed, string.Join("; ", result.Errors.Concat(result.Unsupported)));
        Console.WriteLine($"[nautilus-integration] real engine {result.Engine} exercised on the stop-market ladder.");
        result.EffectiveAssumptions[EngineAssumptionKeys.StopMarketFillConvention].Should().Be(StopFillConventions.TouchAtStopGapAtOpen);

        // The same rule LEAN's ported StopMarketFill and Meridian's conservative mode use.
        var reference = ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.SubmissionBarClose,
            stopMarketFillConvention: StopFillConventions.TouchAtStopGapAtOpen);
        CrossEngineReconciler.Reconcile(reference, result).Agrees.Should().BeTrue();
        // 100,000 − (300 × 100.50 + 3) − (10,120 + 1) − (10,250 + 1) + (9,950 − 1)
        result.EndingCash["USD"].Should().Be(59_424m);
        result.Positions["SYNTH"].Should().Be(400m);
    }

    [Fact]
    public async Task RealEngine_TimeInForceLadder_ExpiresDayOrdersAfterOneSession_AndJudgesIocAtSubmission()
    {
        var scenario = SyntheticEngineScenarios.TimeInForceLadder();
        if (Python is null)
        {
            Console.WriteLine($"[nautilus-integration] {NautilusWorkerOptions.PythonEnvironmentVariable} not set; real-engine time-in-force path NOT exercised.");
            return;
        }

        var first = await Client().RunAsync(scenario);
        first.Status.Should().Be(EngineRunStatus.Completed, string.Join("; ", first.Errors.Concat(first.Unsupported)));
        Console.WriteLine($"[nautilus-integration] real engine {first.Engine} exercised on the time-in-force ladder.");
        first.EffectiveAssumptions[EngineAssumptionKeys.DayTimeInForceConvention].Should().Be(TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission);
        first.EffectiveAssumptions[EngineAssumptionKeys.ImmediateOrCancelConvention].Should().Be(TimeInForceConventions.IocAtSubmissionCloseThenCancel);

        var reference = ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.SubmissionBarClose,
            LimitFillConventions.MarketableAtSubmissionElseTouchAtLimit, StopFillConventions.TouchAtStopGapAtOpen,
            dayTimeInForceConvention: TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission,
            immediateOrCancelConvention: TimeInForceConventions.IocAtSubmissionCloseThenCancel);
        var check = CrossEngineReconciler.Reconcile(reference, first);
        check.Agrees.Should().BeTrue(string.Join("; ", check.Discrepancies.Select(d => $"{d.Category} {d.Subject} {d.Left}->{d.Right}")));
        // 100,000 − (30,150 + 3) − (9,980 + 1) − (10,120 + 1) − (10,050 + 1)
        first.EndingCash["USD"].Should().Be(39_694m);
        first.Positions["SYNTH"].Should().Be(600m);
        first.Warnings.Should().Contain(w => w.Contains("cancelled by the adapter"));

        var native = await NativeScenarioRunner.RunAsync(scenario, Meridian.Backtesting.Sdk.FillConservatism.Conservative);
        var pair = CrossEngineReconciler.Reconcile(native, first);
        pair.Unexplained.Should().BeEmpty(string.Join("; ", pair.Unexplained));

        var second = await Client().RunAsync(scenario);
        var at = DateTimeOffset.UnixEpoch;
        EngineRunManifest.Create("a", scenario, first, ExternalComponentCatalog.NautilusTrader, "test", at)
            .ReproducedBy(EngineRunManifest.Create("b", scenario, second, ExternalComponentCatalog.NautilusTrader, "test", at))
            .Should().BeTrue();
    }
}
