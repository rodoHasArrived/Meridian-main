using FluentAssertions;
using Meridian.Backtesting.Interop;
using Xunit;
using static Meridian.Backtesting.Tests.Interop.EngineScenarioFixtures;

namespace Meridian.Backtesting.Tests.Interop;

/// <summary>
/// Failure-mode and protocol tests for the NautilusTrader worker client, driven by a scripted
/// process runner so they run without Python. The real-engine path is in NautilusWorkerIntegrationTests.
/// </summary>
public sealed class NautilusWorkerClientTests : IDisposable
{
    private const string Probe = """{"schema":"meridian.engine-run-result/v1","status":"available","engine":{"name":"nautilus_trader","version":"1.231.0","adapterVersion":"1.0.0"},"errors":[],"warnings":[],"unsupported":[],"fills":[],"endingCash":{},"positions":[]}""";

    private readonly string _script = Path.Combine(Path.GetTempPath(), $"nautilus-worker-{Guid.NewGuid():N}.py");

    public NautilusWorkerClientTests() => File.WriteAllText(_script, "# stand-in");

    public void Dispose() => File.Delete(_script);

    private NautilusWorkerClient Client(IWorkerProcessRunner runner, bool allowUntested = false)
        => new(new NautilusWorkerOptions
        {
            // Any existing absolute executable; the scripted runner never launches it.
            PythonExecutable = Environment.ProcessPath!,
            WorkerScriptPath = _script,
            Timeout = TimeSpan.FromSeconds(5),
            AllowUntestedEngineVersion = allowUntested
        }, runner);

    private static string Completed(string fills, string cash = """{"USD":"100188"}""", string version = "1.231.0")
        => $$$"""{"schema":"meridian.engine-run-result/v1","status":"completed","engine":{"name":"nautilus_trader","version":"{{{version}}}","adapterVersion":"1.0.0"},"errors":[],"warnings":[],"unsupported":[],"fills":{{{fills}}},"endingCash":{{{cash}}},"positions":[],"effectiveAssumptions":{"accountType":"CASH","fillTiming":"submitted-on-bar-close-fills-at-close","effectiveFeePerUnit":"0.01","slippageProbability":"0","omsType":"NETTING","barExecution":true,"randomSeed":0}}""";

    private const string BuyFill = """{"tradeId":"T-1","barIndex":0,"side":"buy","quantity":"100","price":"100.5","fee":"1","feeCurrency":"USD","eventTimeUtcNanos":"1767646800000000000"}""";
    private const string SellFill = """{"tradeId":"T-2","barIndex":2,"side":"sell","quantity":"100","price":"102.4","fee":"1","feeCurrency":"USD","eventTimeUtcNanos":"1767819600000000000"}""";

    [Fact]
    public async Task Probe_ContainedWorkerReceivesOnlyAllowlistedEnvironment()
    {
        Dictionary<string, string?>? captured = null;
        var runner = new ContainedWorkerProcessRunner(info =>
        {
            captured = new Dictionary<string, string?>(info.Environment);
            throw new InvalidOperationException("Captured the launch without starting Python.");
        });

        var result = await Client(runner).ProbeAsync();

        Assert.False(result.IsAvailable);
        Assert.NotNull(captured);
        Assert.Equal("1", captured["PYTHONNOUSERSITE"]);
        Assert.Equal("1", captured["PYTHONDONTWRITEBYTECODE"]);
        Assert.Empty(captured.Keys.Except(
        [
            "DOTNET_ROOT", "DOTNET_ROOT(x86)", "SystemRoot", "WINDIR",
            "TEMP", "TMP", "TMPDIR", "HOME", "DOTNET_CLI_TELEMETRY_OPTOUT", "DOTNET_NOLOGO",
            "PYTHONNOUSERSITE", "PYTHONDONTWRITEBYTECODE"
        ]));
    }

    [Fact]
    public async Task MissingPython_IsUnavailableWithInstallGuidance()
    {
        var client = new NautilusWorkerClient(new NautilusWorkerOptions
        {
            PythonExecutable = "definitely-not-a-python-" + Guid.NewGuid().ToString("N"),
            WorkerScriptPath = _script
        }, new ScriptedRunner());

        var result = await client.RunAsync(RoundTrip());

        result.Status.Should().Be(EngineRunStatus.Unavailable);
        result.Errors.Single().Should().Contain(NautilusWorkerOptions.PythonEnvironmentVariable);
    }

    [Fact]
    public async Task MissingNautilusPackage_IsUnavailableWithPinnedInstallCommand()
    {
        var runner = new ScriptedRunner(Ok("""{"schema":"meridian.engine-run-result/v1","status":"unavailable","engine":{"name":"nautilus_trader","version":null},"errors":["nautilus_trader is not installed: No module named 'nautilus_trader'"]}""", 3));

        var result = await Client(runner).RunAsync(RoundTrip());

        result.Status.Should().Be(EngineRunStatus.Unavailable);
        result.Errors.Single().Should().Contain("pip install nautilus_trader==1.231.0");
        runner.Calls.Should().Be(1, "no run is attempted once the probe fails");
    }

    [Fact]
    public async Task UnvalidatedEngineVersion_IsUnavailableUnlessExplicitlyAllowed()
    {
        var probe = Probe.Replace("1.231.0", "1.240.0");

        var refused = await Client(new ScriptedRunner(Ok(probe))).RunAsync(RoundTrip());
        var allowed = await Client(new ScriptedRunner(Ok(probe), Ok(Completed($"[{BuyFill},{SellFill}]", version: "1.240.0"))), allowUntested: true)
            .RunAsync(RoundTrip());

        refused.Status.Should().Be(EngineRunStatus.Unavailable);
        refused.Engine.EngineVersion.Should().Be("1.240.0");
        allowed.Status.Should().Be(EngineRunStatus.Completed);
        allowed.Engine.EngineVersion.Should().Be("1.240.0");
        allowed.Warnings.Should().Contain(w => w.Contains("not the validated version"));
    }

    [Fact]
    public async Task WorkerCrash_IsFailedWithStderrContext()
    {
        var runner = new ScriptedRunner(Ok(Probe), new WorkerProcessOutcome(true, 139, string.Empty, "Segmentation fault in matching engine", false, null));

        var result = await Client(runner).RunAsync(RoundTrip());

        result.Status.Should().Be(EngineRunStatus.Failed);
        result.Errors.Single().Should().Contain("139").And.Contain("Segmentation fault");
    }

    [Fact]
    public async Task Timeout_IsReportedAsTimedOut()
    {
        var runner = new ScriptedRunner(Ok(Probe), new WorkerProcessOutcome(true, null, string.Empty, string.Empty, true, null));

        (await Client(runner).RunAsync(RoundTrip())).Status.Should().Be(EngineRunStatus.TimedOut);
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var runner = new ScriptedRunner(Ok(Probe)) { HonourCancellation = true };

        var run = () => Client(runner).RunAsync(RoundTrip(), cts.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task UnsupportedScenario_IsRejectedBeforeAnyProcessStarts()
    {
        var runner = new ScriptedRunner();
        var scenario = RoundTrip() with
        {
            Instrument = new ScenarioInstrument("ESZ6", null, "USD", 2, 50m, ScenarioInstrumentKind.Future),
            Orders = [new ScheduledOrder(0, ScenarioOrderSide.Buy, 1.5m, ScenarioOrderType.Limit, 99.005m)]
        };

        var result = await Client(runner).RunAsync(scenario);

        result.Status.Should().Be(EngineRunStatus.Rejected);
        result.Unsupported.Should().Contain(u => u.Contains("Future"))
            .And.Contain(u => u.Contains("multiplier"))
            .And.Contain(u => u.Contains("price grid"))
            .And.Contain(u => u.Contains("fractional"));
        runner.Calls.Should().Be(0);
    }

    [Fact]
    public async Task CompletedRun_IsNormalizedWithEngineDeclaredAssumptions()
    {
        var runner = new ScriptedRunner(Ok(Probe), Ok("library noise on stdout\n" + Completed($"[{BuyFill},{SellFill}]")));

        var result = await Client(runner).RunAsync(RoundTrip());

        result.Status.Should().Be(EngineRunStatus.Completed);
        result.Fills.Select(f => (f.SubmittedBarIndex, f.Price, f.Fee)).Should().Equal((0, 100.5m, 1m), (2, 102.4m, 1m));
        result.Fills[0].EventTimeUtc.Should().Be(RoundTrip().Bars[0].CloseTimeUtc);
        result.EffectiveAssumptions[EngineAssumptionKeys.FillConvention].Should().Be(BarFillConventions.SubmissionBarClose);
        result.EffectiveAssumptions[EngineAssumptionKeys.FeePerUnit].Should().Be("0.01");
        result.EndingCash["USD"].Should().Be(100_188m);
    }

    [Fact]
    public async Task DuplicateFillNotification_FailsClosedInsteadOfCountingTwice()
    {
        var runner = new ScriptedRunner(Ok(Probe), Ok(Completed($"[{BuyFill},{BuyFill},{SellFill}]")));

        var result = await Client(runner).RunAsync(RoundTrip());

        result.Status.Should().Be(EngineRunStatus.Failed);
        result.Fills.Should().BeEmpty();
        result.Errors.Should().Contain(e => e.Contains("T-1") && e.Contains("more than once"));
    }

    [Fact]
    public async Task OutOfOrderFills_AreAcceptedAndMatchedToTheirOrders()
    {
        var runner = new ScriptedRunner(Ok(Probe), Ok(Completed($"[{SellFill},{BuyFill}]")));

        var result = await Client(runner).RunAsync(RoundTrip());
        var reconciliation = CrossEngineReconciler.Reconcile(
            ReferenceScenarioCalculator.Calculate(RoundTrip(0.01m), BarFillConventions.SubmissionBarClose), result);

        result.Status.Should().Be(EngineRunStatus.Completed);
        reconciliation.Agrees.Should().BeTrue(string.Join("; ", reconciliation.Discrepancies));
    }

    [Fact]
    public async Task FillForAnUnscheduledOrderOrOverfill_FailsClosed()
    {
        var stray = BuyFill.Replace("\"barIndex\":0", "\"barIndex\":1").Replace("T-1", "T-9");
        var overfill = BuyFill.Replace("\"quantity\":\"100\"", "\"quantity\":\"150\"");

        (await Client(new ScriptedRunner(Ok(Probe), Ok(Completed($"[{stray}]")))).RunAsync(RoundTrip()))
            .Status.Should().Be(EngineRunStatus.Failed);
        (await Client(new ScriptedRunner(Ok(Probe), Ok(Completed($"[{overfill}]")))).RunAsync(RoundTrip()))
            .Errors.Should().Contain(e => e.Contains("more than the 100 ordered"));
    }

    [Fact]
    public async Task EngineVersionChangingBetweenProbeAndRun_FailsClosed()
    {
        var runner = new ScriptedRunner(Ok(Probe), Ok(Completed($"[{BuyFill},{SellFill}]", version: "1.232.0")));

        var result = await Client(runner).RunAsync(RoundTrip());

        result.Status.Should().Be(EngineRunStatus.Failed);
        result.Errors.Single().Should().Contain("environment changed");
    }

    [Fact]
    public void Request_CarriesDecimalStringsAndNoMeridianIdentityBeyondTheTicker()
    {
        var scenario = RoundTrip() with { Instrument = new ScenarioInstrument("SYNTH", "sm-0001-secret-id", "USD") };

        var json = NautilusWorkerClient.BuildRequest(scenario);

        json.Should().Contain("\"close\":\"100.5\"").And.Contain("\"perUnit\":\"0.005\"").And.Contain("\"barSpec\":\"1-DAY\"");
        json.Should().NotContain("sm-0001-secret-id");
    }

    private static readonly EngineScenario TwoLimits = RoundTrip(0.01m) with
    {
        Orders =
        [
            new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m),
            new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.Limit, 100.60m),
            new ScheduledOrder(1, ScenarioOrderSide.Sell, 100m, ScenarioOrderType.Limit, 102.50m)
        ]
    };

    private const string LimitSettings = "\"limitFillModel\":\"l1-bar-marketable-at-submission-close-else-touch-at-limit\",\"probFillOnLimit\":\"1\",\"liquidityConsumption\":false,\"barAdaptiveHighLowOrdering\":false,\"limitTimeInForce\":\"gtc\"";

    private static string CompletedWithLimits(string fills, string limitSettings = LimitSettings)
        => Completed(fills, """{"USD":"99749.0"}""").Replace("\"randomSeed\":0}", "\"randomSeed\":0," + limitSettings + "}");

    private const string MarketFill = """{"tradeId":"T-1","barIndex":0,"side":"buy","orderType":"market","quantity":"100","price":"100.5","fee":"1","feeCurrency":"USD","eventTimeUtcNanos":"1767646800000000000"}""";
    private const string LimitBuyFill = """{"tradeId":"T-2","barIndex":0,"side":"buy","orderType":"limit","limitPrice":"100.6","liquiditySide":"taker","quantity":"100","price":"100.5","fee":"1","feeCurrency":"USD","eventTimeUtcNanos":"1767646800000000000"}""";
    private const string LimitSellFill = """{"tradeId":"T-3","barIndex":1,"side":"sell","orderType":"limit","limitPrice":"102.5","liquiditySide":"maker","quantity":"100","price":"102.5","fee":"1","feeCurrency":"USD","eventTimeUtcNanos":"1767819600000000000"}""";

    [Fact]
    public void LimitRequest_CarriesTheLimitPriceAsADecimalStringAndGoodTilCancelled()
    {
        var json = NautilusWorkerClient.BuildRequest(TwoLimits);

        json.Should().Contain("\"type\":\"limit\",\"limitPrice\":\"100.6\",\"timeInForce\":\"gtc\"")
            .And.Contain("\"type\":\"market\"");
        json.Should().NotContain("\"type\":\"market\",\"limitPrice\"");
    }

    [Fact]
    public async Task LimitFills_AreMatchedToTheirOwnOrder_AndTheConventionIsDeclaredOnlyUnderTheObservedSettings()
    {
        var runner = new ScriptedRunner(Ok(Probe), Ok(CompletedWithLimits($"[{MarketFill},{LimitBuyFill},{LimitSellFill}]")));

        var result = await Client(runner).RunAsync(TwoLimits);

        result.Status.Should().Be(EngineRunStatus.Completed, string.Join("; ", result.Errors));
        result.Fills.Where(f => f.OrderType == ScenarioOrderType.Limit).Select(f => (f.LimitPrice, f.Price))
            .Should().Equal((100.60m, 100.5m), (102.50m, 102.5m));
        result.EffectiveAssumptions[EngineAssumptionKeys.LimitFillConvention]
            .Should().Be(LimitFillConventions.MarketableAtSubmissionElseTouchAtLimit);

        // Any other probability of filling at the limit is not the convention the adapter was validated under.
        var probabilistic = new ScriptedRunner(Ok(Probe),
            Ok(CompletedWithLimits($"[{MarketFill},{LimitBuyFill},{LimitSellFill}]", LimitSettings.Replace("\"probFillOnLimit\":\"1\"", "\"probFillOnLimit\":\"0.5\""))));
        (await Client(probabilistic).RunAsync(TwoLimits)).EffectiveAssumptions[EngineAssumptionKeys.LimitFillConvention].Should().Be("unknown");
    }

    [Fact]
    public async Task LimitFillWorseThanItsLimit_FailsClosed()
    {
        var worse = LimitSellFill.Replace("\"price\":\"102.5\"", "\"price\":\"102.4\"");
        var runner = new ScriptedRunner(Ok(Probe), Ok(CompletedWithLimits($"[{MarketFill},{LimitBuyFill},{worse}]")));

        var result = await Client(runner).RunAsync(TwoLimits);

        result.Status.Should().Be(EngineRunStatus.Failed);
        result.Errors.Should().ContainSingle(e => e.Contains("worse than its order's limit price 102.5"));
    }

    [Fact]
    public async Task LimitFillForALimitPriceNobodyScheduled_OrMislabelledAsMarket_FailsClosed()
    {
        var unknownLimit = LimitBuyFill.Replace("\"limitPrice\":\"100.6\"", "\"limitPrice\":\"100.7\"");
        var mislabelled = LimitSellFill.Replace("\"orderType\":\"limit\",\"limitPrice\":\"102.5\",", "\"orderType\":\"market\",");

        var first = await Client(new ScriptedRunner(Ok(Probe), Ok(CompletedWithLimits($"[{MarketFill},{unknownLimit}]")))).RunAsync(TwoLimits);
        var second = await Client(new ScriptedRunner(Ok(Probe), Ok(CompletedWithLimits($"[{MarketFill},{mislabelled}]")))).RunAsync(TwoLimits);

        first.Status.Should().Be(EngineRunStatus.Failed);
        first.Errors.Should().ContainSingle(e => e.Contains("does not match any scheduled order") && e.Contains("@ 100.7"));
        second.Status.Should().Be(EngineRunStatus.Failed);
        second.Errors.Should().ContainSingle(e => e.Contains("does not match any scheduled order"));
    }

    private static readonly EngineScenario OneStop = RoundTrip(0.01m) with
    {
        Orders =
        [
            new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m),
            new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.StopMarket, StopPrice: 101.50m)
        ]
    };

    private const string StopSettings = "\"stopMarketFillModel\":\"l1-bar-touch-at-stop-gap-at-open\",\"stopTriggerType\":\"LAST_PRICE\",\"rejectStopOrders\":true,\"barAdaptiveHighLowOrdering\":false";

    private static string CompletedWithStops(string fills, string stopSettings = StopSettings)
        => Completed(fills, """{"USD":"79747.0"}""").Replace("\"randomSeed\":0}", "\"randomSeed\":0," + stopSettings + "}");

    // Bar 1 (close 2026-01-06T21:00Z) has high 102.00 and opens 100.60, so a 101.50 buy stop fills at the stop.
    private const string StopFill = """{"tradeId":"T-4","barIndex":0,"side":"buy","orderType":"stop_market","stopPrice":"101.5","liquiditySide":"taker","quantity":"100","price":"101.5","fee":"1","feeCurrency":"USD","eventTimeUtcNanos":"1767733200000000000"}""";

    [Fact]
    public void StopMarketRequest_CarriesTheStopPriceAndGoodTilCancelled()
    {
        var json = NautilusWorkerClient.BuildRequest(OneStop);

        json.Should().Contain("\"type\":\"stop_market\",\"stopPrice\":\"101.5\",\"timeInForce\":\"gtc\"");
    }

    [Fact]
    public async Task StopLimitScenario_IsRejectedBeforeLaunchWithTheObservedReason()
    {
        var runner = new ScriptedRunner();
        var scenario = SyntheticEngineScenarios.StopLimitLadder();

        var result = await Client(runner).RunAsync(scenario);

        result.Status.Should().Be(EngineRunStatus.Rejected);
        result.Unsupported.Should().OnlyContain(u => u.Contains("outside the bar's traded range"));
        runner.Calls.Should().Be(0);
    }

    [Fact]
    public async Task StopMarketFill_IsMatchedToItsStop_AndDeclaresTheConventionOnlyUnderTheObservedSettings()
    {
        var runner = new ScriptedRunner(Ok(Probe), Ok(CompletedWithStops($"[{MarketFill},{StopFill}]")));

        var result = await Client(runner).RunAsync(OneStop);

        result.Status.Should().Be(EngineRunStatus.Completed, string.Join("; ", result.Errors));
        result.Fills.Single(f => f.OrderType == ScenarioOrderType.StopMarket).StopPrice.Should().Be(101.50m);
        result.EffectiveAssumptions[EngineAssumptionKeys.StopMarketFillConvention].Should().Be(StopFillConventions.TouchAtStopGapAtOpen);

        var mid = new ScriptedRunner(Ok(Probe), Ok(CompletedWithStops($"[{MarketFill},{StopFill}]", StopSettings.Replace("LAST_PRICE", "MID_POINT"))));
        (await Client(mid).RunAsync(OneStop)).EffectiveAssumptions[EngineAssumptionKeys.StopMarketFillConvention].Should().Be("unknown");
    }

    [Fact]
    public async Task StopFillStampedOnItsSubmissionBar_OrForAnUnscheduledStop_FailsClosed()
    {
        var early = StopFill.Replace("1767733200000000000", "1767646800000000000");
        var wrongStop = StopFill.Replace("\"stopPrice\":\"101.5\"", "\"stopPrice\":\"101.6\"");

        var first = await Client(new ScriptedRunner(Ok(Probe), Ok(CompletedWithStops($"[{MarketFill},{early}]")))).RunAsync(OneStop);
        var second = await Client(new ScriptedRunner(Ok(Probe), Ok(CompletedWithStops($"[{MarketFill},{wrongStop}]")))).RunAsync(OneStop);

        first.Status.Should().Be(EngineRunStatus.Failed);
        first.Errors.Should().ContainSingle(e => e.Contains("cannot fill before the next bar"));
        second.Status.Should().Be(EngineRunStatus.Failed);
        second.Errors.Should().ContainSingle(e => e.Contains("stop 101.6"));
    }

    private static WorkerProcessOutcome Ok(string stdout, int exitCode = 0) => new(true, exitCode, stdout, string.Empty, false, null);

    private sealed class ScriptedRunner(params WorkerProcessOutcome[] outcomes) : IWorkerProcessRunner
    {
        private readonly Queue<WorkerProcessOutcome> _outcomes = new(outcomes);

        public int Calls { get; private set; }
        public bool HonourCancellation { get; init; }

        public Task<WorkerProcessOutcome> RunAsync(string executable, IReadOnlyList<string> arguments, string standardInput,
            TimeSpan timeout, CancellationToken ct)
        {
            if (HonourCancellation)
                ct.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(_outcomes.Count > 0
                ? _outcomes.Dequeue()
                : throw new InvalidOperationException("Unexpected worker launch."));
        }
    }
}
