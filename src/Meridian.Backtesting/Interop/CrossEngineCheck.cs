using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.InteropServices;
using Meridian.Storage.Archival;

namespace Meridian.Backtesting.Interop;

/// <summary>Built-in synthetic scenarios for engine checks. Never observed market data.</summary>
public static class SyntheticEngineScenarios
{
    /// <summary>
    /// Four daily bars; buy 100 at bar 0's close and sell 100 at bar 2's close, $0.005 per share.
    /// Hand-checkable: submission-close fills are 100.50 and 102.40; next-bar midpoint fills are
    /// 101.175 and 101.70.
    /// </summary>
    public static EngineScenario RoundTrip(decimal perUnitCommission = 0.005m)
    {
        static ScenarioBar Bar(int day, decimal open, decimal high, decimal low, decimal close)
        {
            var session = new DateOnly(2026, 1, 5).AddDays(day);
            return new ScenarioBar(session, new DateTimeOffset(session.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero),
                open, high, low, close, 100_000);
        }

        return new EngineScenario(
            "synthetic.round-trip",
            "1",
            new ScenarioInstrument("SYNTH", null, "USD"),
            [
                Bar(0, 100.00m, 101.00m, 99.00m, 100.50m),
                Bar(1, 100.60m, 102.00m, 100.10m, 101.75m),
                Bar(2, 101.80m, 103.00m, 101.20m, 102.40m),
                Bar(3, 102.30m, 102.90m, 100.80m, 101.10m)
            ],
            [new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m), new ScheduledOrder(2, ScenarioOrderSide.Sell, 100m)],
            StartingCash: 100_000m,
            PerUnitCommission: perUnitCommission,
            IsSynthetic: true,
            DataProvenance: "meridian:SyntheticEngineScenarios.RoundTrip");
    }

    /// <summary>
    /// Six daily bars built so every <see cref="LimitFillConventions"/> value fills the same four
    /// good-til-cancelled limit orders differently. At bar 0's close: market buy 300, then limit buy
    /// A @ 100.60 (marketable at the 100.50 close), limit buy B @ 99.80 (touched on bar 1, traded
    /// through on bar 3), limit sell C @ 101.50 (bar 2 opens exactly at it, bar 4 gaps through it) and
    /// limit sell D @ 102.00 (bar 4 gaps through it). $0.01 per share, so fee precision plays no part.
    /// <list type="table">
    ///   <listheader><term>Convention</term><description>A / B / C / D fills</description></listheader>
    ///   <item><term>LEAN trade-through</term><description>b1 100.60 / b3 99.80 / b4 102.50 / b4 102.50</description></item>
    ///   <item><term>Meridian conservative</term><description>b1 100.60 / b3 99.80 / b2 101.50 / b4 102.50</description></item>
    ///   <item><term>Touch at limit</term><description>b1 100.60 / b1 99.80 / b2 101.50 / b4 102.00</description></item>
    ///   <item><term>NautilusTrader L1</term><description>b0 100.50 / b1 99.80 / b2 101.50 / b4 102.00</description></item>
    /// </list>
    /// </summary>
    public static EngineScenario LimitLadder()
    {
        static ScenarioBar Bar(int day, decimal open, decimal high, decimal low, decimal close)
        {
            var session = new DateOnly(2026, 2, 2).AddDays(day);
            return new ScenarioBar(session, new DateTimeOffset(session.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero),
                open, high, low, close, 100_000);
        }

        return new EngineScenario(
            "synthetic.limit-ladder",
            "1",
            new ScenarioInstrument("SYNTH", null, "USD"),
            [
                Bar(0, 100.00m, 100.80m, 99.90m, 100.50m),
                Bar(1, 100.70m, 101.20m, 99.80m, 100.90m),
                Bar(2, 101.50m, 101.50m, 101.00m, 101.20m),
                Bar(3, 101.00m, 101.40m, 99.50m, 99.90m),
                Bar(4, 102.50m, 103.00m, 102.20m, 102.80m),
                Bar(5, 102.60m, 102.90m, 102.10m, 102.40m)
            ],
            [
                new ScheduledOrder(0, ScenarioOrderSide.Buy, 300m),
                new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.Limit, 100.60m),
                new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.Limit, 99.80m),
                new ScheduledOrder(0, ScenarioOrderSide.Sell, 100m, ScenarioOrderType.Limit, 101.50m),
                new ScheduledOrder(0, ScenarioOrderSide.Sell, 100m, ScenarioOrderType.Limit, 102.00m)
            ],
            StartingCash: 100_000m,
            PerUnitCommission: 0.01m,
            IsSynthetic: true,
            DataProvenance: "meridian:SyntheticEngineScenarios.LimitLadder");
    }

    /// <summary>
    /// The limit-ladder bars with stop-market orders at bar 0's 100.50 close: market buy 300, buy stop
    /// 101.20 (bar 1's high touches it), buy stop 102.00 (bar 4 gaps through it at 102.50) and sell
    /// stop 99.50 (bar 3's low touches it). The touch-at-stop rule shared by LEAN, Meridian
    /// conservative and NautilusTrader fills 101.20 / 102.50 / 99.50; Meridian optimistic fills at
    /// the trigger bars' midpoints 100.80 / 102.65 / 100.45.
    /// </summary>
    public static EngineScenario StopMarketLadder() => LimitLadder() with
    {
        ScenarioId = "synthetic.stop-market-ladder",
        Version = "1",
        Orders =
        [
            new ScheduledOrder(0, ScenarioOrderSide.Buy, 300m),
            new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.StopMarket, StopPrice: 101.20m),
            new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.StopMarket, StopPrice: 102.00m),
            new ScheduledOrder(0, ScenarioOrderSide.Sell, 100m, ScenarioOrderType.StopMarket, StopPrice: 99.50m)
        ],
        DataProvenance = "meridian:SyntheticEngineScenarios.StopMarketLadder"
    };

    /// <summary>
    /// The limit-ladder bars with stop-limit orders at bar 0's close: market buy 300, buy stop 101.20
    /// limit 101.40 (bar 1's high only touches the stop) and sell stop 99.80 limit 99.70 (bar 1's low
    /// only touches the stop; bar 3 trades through it).
    /// <list type="table">
    ///   <listheader><term>Convention</term><description>buy / sell fills</description></listheader>
    ///   <item><term>LEAN strict trigger</term><description>b2 101.40 / b3 99.70</description></item>
    ///   <item><term>Meridian conservative</term><description>b1 101.20 / b1 99.80</description></item>
    ///   <item><term>Meridian optimistic</term><description>b1 101.40 / b1 99.70</description></item>
    /// </list>
    /// </summary>
    public static EngineScenario StopLimitLadder() => LimitLadder() with
    {
        ScenarioId = "synthetic.stop-limit-ladder",
        Version = "1",
        Orders =
        [
            new ScheduledOrder(0, ScenarioOrderSide.Buy, 300m),
            new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.StopLimit, 101.40m, 101.20m),
            new ScheduledOrder(0, ScenarioOrderSide.Sell, 100m, ScenarioOrderType.StopLimit, 99.70m, 99.80m)
        ],
        DataProvenance = "meridian:SyntheticEngineScenarios.StopLimitLadder"
    };

    /// <summary>
    /// Five daily bars with thin volume and market orders larger than a bar can absorb at one print.
    /// At bar 0's close: market buy A 800 and market buy B 200; at bar 2's close: market sell 600.
    /// $0.01 per share, starting cash 200,000 USD.
    /// <list type="table">
    ///   <listheader><term>Convention</term><description>A / B / sell fills</description></listheader>
    ///   <item><term>Next-bar midpoint, uncapped</term><description>800 @ 100.75 / 200 @ 100.75 / 600 @ 100.70</description></item>
    ///   <item><term>Next-bar midpoint, 10% cap shared per bar</term><description>120 @ 100.75 / none / 90 @ 100.70 (remainders expire)</description></item>
    ///   <item><term>Submission close, uncapped</term><description>800 @ 100.40 / 200 @ 100.40 / 600 @ 100.90</description></item>
    ///   <item><term>NautilusTrader last print, then one tick</term><description>503 @ 100.40 + 297 @ 100.41 / 200 @ 100.40 / 450 @ 100.90 + 150 @ 100.89</description></item>
    /// </list>
    /// Bar 0's last print is its close (volume 2,003: quarters of 500, close 503). Bar 2 closes at its
    /// low, so its last print is the 450-share low print. The cap is one budget per bar and symbol, shared
    /// by every order filling on that bar, so A takes bar 1's whole 120 shares and B fills nothing.
    /// </summary>
    public static EngineScenario ThinLiquidity()
    {
        static ScenarioBar Bar(int day, decimal open, decimal high, decimal low, decimal close, long volume)
        {
            var session = new DateOnly(2026, 3, 2).AddDays(day);
            return new ScenarioBar(session, new DateTimeOffset(session.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero),
                open, high, low, close, volume);
        }

        return new EngineScenario(
            "synthetic.thin-liquidity",
            "1",
            new ScenarioInstrument("SYNTH", null, "USD"),
            [
                Bar(0, 100.00m, 100.60m, 99.80m, 100.40m, 2_003),
                Bar(1, 100.50m, 101.20m, 100.30m, 101.00m, 1_200),
                Bar(2, 101.10m, 101.60m, 100.90m, 100.90m, 1_800),
                Bar(3, 100.80m, 101.00m, 100.20m, 100.60m, 900),
                Bar(4, 100.60m, 100.90m, 100.40m, 100.70m, 1_500)
            ],
            [
                new ScheduledOrder(0, ScenarioOrderSide.Buy, 800m),
                new ScheduledOrder(0, ScenarioOrderSide.Buy, 200m),
                new ScheduledOrder(2, ScenarioOrderSide.Sell, 600m)
            ],
            StartingCash: 200_000m,
            PerUnitCommission: 0.01m,
            IsSynthetic: true,
            DataProvenance: "meridian:SyntheticEngineScenarios.ThinLiquidity");
    }

    /// <summary>
    /// The limit-ladder bars with day and immediate-or-cancel orders, all submitted at bar 0's 100.50
    /// close after a market buy of 300: day limit buy @ 99.80 (bar 1's low only touches it; bar 3 trades
    /// through it), day limit sell @ 101.50 (bar 2 opens at it), day stop-market buy @ 101.20 (bar 1's
    /// high touches it), day stop-market sell @ 99.50 (bar 3's low touches it), and immediate-or-cancel
    /// limits buy @ 100.60 (marketable at the close), buy @ 99.50 and sell @ 100.80 (bar 1 trades
    /// through it). Under the day convention every day order works through bar 1 only.
    /// <list type="table">
    ///   <listheader><term>Engine conventions</term><description>day buy 99.80 / day stop buy 101.20 / IOC buy 100.60 / IOC sell 100.80</description></listheader>
    ///   <item><term>Meridian conservative (IOC on bar 1)</term><description>none / b1 101.20 / b1 100.60 / b1 100.80</description></item>
    ///   <item><term>NautilusTrader 1.231.0 via adapter (IOC at submission)</term><description>b1 99.80 / b1 101.20 / b0 100.50 / none</description></item>
    /// </list>
    /// No convention fills the day sell @ 101.50, the day stop sell @ 99.50 or the IOC buy @ 99.50;
    /// as good-til-cancelled orders the first two would fill on bars 2 and 3. $0.01 per share.
    /// </summary>
    public static EngineScenario TimeInForceLadder() => LimitLadder() with
    {
        ScenarioId = "synthetic.time-in-force-ladder",
        Version = "1",
        Orders =
        [
            new ScheduledOrder(0, ScenarioOrderSide.Buy, 300m),
            new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.Limit, 99.80m, TimeInForce: ScenarioTimeInForce.Day),
            new ScheduledOrder(0, ScenarioOrderSide.Sell, 100m, ScenarioOrderType.Limit, 101.50m, TimeInForce: ScenarioTimeInForce.Day),
            new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.StopMarket, StopPrice: 101.20m, TimeInForce: ScenarioTimeInForce.Day),
            new ScheduledOrder(0, ScenarioOrderSide.Sell, 100m, ScenarioOrderType.StopMarket, StopPrice: 99.50m, TimeInForce: ScenarioTimeInForce.Day),
            new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.Limit, 100.60m, TimeInForce: ScenarioTimeInForce.ImmediateOrCancel),
            new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.Limit, 99.50m, TimeInForce: ScenarioTimeInForce.ImmediateOrCancel),
            new ScheduledOrder(0, ScenarioOrderSide.Sell, 100m, ScenarioOrderType.Limit, 100.80m, TimeInForce: ScenarioTimeInForce.ImmediateOrCancel)
        ],
        DataProvenance = "meridian:SyntheticEngineScenarios.TimeInForceLadder"
    };

    /// <summary>Built-in scenarios by CLI name.</summary>
    public static IReadOnlyDictionary<string, Func<EngineScenario>> ByName { get; } =
        new Dictionary<string, Func<EngineScenario>>(StringComparer.OrdinalIgnoreCase)
        {
            ["round-trip"] = () => RoundTrip(),
            ["limit-ladder"] = LimitLadder,
            ["stop-market-ladder"] = StopMarketLadder,
            ["stop-limit-ladder"] = StopLimitLadder,
            ["thin-liquidity"] = ThinLiquidity,
            ["time-in-force-ladder"] = TimeInForceLadder
        };
}

/// <summary>
/// The set of order-type conventions one engine uses, so a scenario mixing order types can be
/// evaluated "as LEAN would", "as Meridian conservative would", and so on. A null entry means the
/// family has no characterised rule for that order type and cannot evaluate such scenarios.
/// </summary>
/// <param name="DayTimeInForce">The family's day-order rule, one of <see cref="TimeInForceConventions.Day"/>.</param>
/// <param name="ImmediateOrCancel">The family's immediate-or-cancel rule, or null when the engine has none (LEAN has no IOC time in force).</param>
public sealed record ConventionFamily(string Name, string LimitFill, string StopMarketFill, string? StopLimitFill,
    string? DayTimeInForce = null, string? ImmediateOrCancel = null)
{
    public static IReadOnlyList<ConventionFamily> All { get; } =
    [
        new("quantconnect-lean", LimitFillConventions.TradeThroughGapAtOpen, StopFillConventions.TouchAtStopGapAtOpen,
            StopFillConventions.StrictTriggerCloseInsideLimitThenTradeThrough,
            TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission, null),
        new("meridian-conservative", LimitFillConventions.OpenAtOrThroughElseTradeThrough, StopFillConventions.TouchAtStopGapAtOpen,
            StopFillConventions.TouchTriggerWorstInLimitThenOpenOrTradeThrough,
            TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission, TimeInForceConventions.IocFirstBarAfterSubmissionThenCancel),
        new("meridian-optimistic", LimitFillConventions.TouchAtLimit, StopFillConventions.TouchTriggerBarMidpoint,
            StopFillConventions.TouchTriggerThenTouchAtLimit,
            TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission, TimeInForceConventions.IocFirstBarAfterSubmissionThenCancel),
        // NautilusTrader 1.231.0 stop-limit fills on bars were observed outside the bars' traded range
        // and are not characterised; see the interop assessment. Day orders follow Meridian's adapter,
        // which cancels them itself; NautilusTraderVenueDay shows the venue left alone.
        new("nautilus-trader-1.231.0", LimitFillConventions.MarketableAtSubmissionElseTouchAtLimit, StopFillConventions.TouchAtStopGapAtOpen, null,
            TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission, TimeInForceConventions.IocAtSubmissionCloseThenCancel)
    ];

    /// <summary>
    /// NautilusTrader 1.231.0 without the adapter's day expiry: its simulated venue leaves DAY orders
    /// working. Used only to quantify what the adapter's cancellation changes.
    /// </summary>
    public static ConventionFamily NautilusTraderVenueDay { get; } = All[^1] with
    {
        Name = "nautilus-trader-1.231.0-venue-day",
        DayTimeInForce = TimeInForceConventions.DayNotExpiredByVenue
    };

    /// <summary>False when the family has no rule for an order type or time in force the scenario uses.</summary>
    public bool CanEvaluate(EngineScenario scenario)
        => (!scenario.HasStopLimitOrders || StopLimitFill is not null)
           && (!scenario.HasDayOrders || DayTimeInForce is not null)
           && (!scenario.HasImmediateOrCancelOrders || ImmediateOrCancel is not null);

    /// <summary>The independent expectation under this family's conventions, with next-bar midpoint market fills.</summary>
    public EngineRunResult Evaluate(EngineScenario scenario)
        => ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.NextBarOpenCloseMidpoint,
            scenario.HasLimitOrders ? LimitFill : null, scenario.HasStopMarketOrders ? StopMarketFill : null,
            scenario.HasStopLimitOrders ? StopLimitFill : null,
            dayTimeInForceConvention: scenario.HasDayOrders ? DayTimeInForce : null,
            immediateOrCancelConvention: scenario.HasImmediateOrCancelOrders ? ImmediateOrCancel : null);
}

/// <summary>The independent expectation for a scenario under one engine family's conventions.</summary>
public sealed record ConventionFamilyOutcome(ConventionFamily Family, EngineRunResult Reference);

/// <summary>
/// The independent expectation for one scenario under one limit convention, so an operator can see
/// how much the outcome depends on an assumption bars cannot settle.
/// </summary>
public sealed record LimitConventionOutcome(string LimitFillConvention, EngineRunResult Reference);

/// <summary>
/// The independent expectation for one scenario under one market-fill and bar-liquidity convention
/// pair, so an operator can see how much the outcome depends on liquidity the bars do not show.
/// </summary>
public sealed record LiquidityConventionOutcome(
    string FillConvention,
    string BarLiquidityConvention,
    decimal? ParticipationRate,
    EngineRunResult Reference);

/// <summary>One engine's run and how it compares with the independent expectation for its convention.</summary>
public sealed record CrossEngineCheckEntry(
    EngineRunResult Result,
    EngineRunManifest Manifest,
    CrossEngineReconciliation? AgainstReference);

/// <summary>Results of running one scenario on every available engine.</summary>
public sealed record CrossEngineCheckReport(
    EngineScenario Scenario,
    IReadOnlyList<CrossEngineCheckEntry> Entries,
    CrossEngineReconciliation? NativeVersusNautilus)
{
    /// <summary>
    /// Reference outcomes under every limit convention, with the native market-order convention (and
    /// Meridian's conservative stop and native time-in-force rules where the scenario needs them);
    /// empty when the scenario has no limit orders.
    /// </summary>
    public IReadOnlyList<LimitConventionOutcome> LimitConventionSensitivity { get; init; } = [];

    /// <summary>
    /// Reference outcomes for a scenario with stop orders under each engine family's conventions
    /// (market orders: next-bar midpoint). Families with no rule for an order type in the scenario
    /// are left out. Empty when the scenario has no stop orders.
    /// </summary>
    public IReadOnlyList<ConventionFamilyOutcome> StopConventionSensitivity { get; init; } = [];

    /// <summary>
    /// Reference outcomes under each characterised market-fill and liquidity pairing. Empty unless
    /// some order exceeds a quarter of a bar's volume or the native run was capped.
    /// </summary>
    public IReadOnlyList<LiquidityConventionOutcome> LiquidityConventionSensitivity { get; init; } = [];

    /// <summary>
    /// Reference outcomes for a scenario with day or immediate-or-cancel orders under each engine
    /// family's conventions, plus NautilusTrader's venue left to itself (day orders never expire).
    /// Families with no rule for the scenario's time in force are left out (LEAN has no IOC).
    /// </summary>
    public IReadOnlyList<ConventionFamilyOutcome> TimeInForceConventionSensitivity { get; init; } = [];
}

/// <summary>
/// Runs a scenario on Meridian's native engine and, when available, NautilusTrader; checks each
/// against the independent reference for its own declared fill convention; then reconciles the two
/// engines and attributes their differences. Optional external engines that are missing degrade to
/// an explicit unavailable entry; the native run and its check always proceed.
/// </summary>
public static class CrossEngineCheck
{
    public static Task<CrossEngineCheckReport> RunAsync(
        EngineScenario scenario,
        NautilusWorkerClient? nautilus,
        TimeProvider clock,
        CancellationToken ct = default)
        => RunAsync(scenario, nautilus, clock, FillConservatism.Conservative, ct);

    /// <param name="nativeConservatism">Limit/stop semantics for the native engine run.</param>
    public static Task<CrossEngineCheckReport> RunAsync(
        EngineScenario scenario,
        NautilusWorkerClient? nautilus,
        TimeProvider clock,
        FillConservatism nativeConservatism,
        CancellationToken ct = default)
        => RunAsync(scenario, nautilus, clock, nativeConservatism, nativeMaxParticipationRate: 0m, ct);

    /// <summary>The participation cap the liquidity sensitivity shows when the native run is uncapped.</summary>
    public const decimal DefaultSensitivityParticipationRate = 0.10m;

    /// <param name="nativeConservatism">Limit/stop semantics for the native engine run.</param>
    /// <param name="nativeMaxParticipationRate">Participation cap for the native run, one budget per bar and symbol shared by all orders; 0 leaves it uncapped.</param>
    public static async Task<CrossEngineCheckReport> RunAsync(
        EngineScenario scenario,
        NautilusWorkerClient? nautilus,
        TimeProvider clock,
        FillConservatism nativeConservatism,
        decimal nativeMaxParticipationRate,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(clock);
        var runtime = $"{RuntimeInformation.FrameworkDescription}; {RuntimeInformation.OSDescription}";
        var entries = new List<CrossEngineCheckEntry>();

        var native = await NativeScenarioRunner.RunAsync(scenario, nativeConservatism, nativeMaxParticipationRate, ct).ConfigureAwait(false);
        entries.Add(Entry(scenario, native, ExternalComponentCatalog.MeridianNative, runtime, clock));

        EngineRunResult? external = null;
        if (nautilus is not null)
        {
            external = await nautilus.RunAsync(scenario, ct).ConfigureAwait(false);
            entries.Add(Entry(scenario, external, ExternalComponentCatalog.NautilusTrader, runtime, clock));
        }

        var pair = external is { Status: EngineRunStatus.Completed } && native.Status == EngineRunStatus.Completed
            ? CrossEngineReconciler.Reconcile(native, external)
            : null;
        var sensitivity = scenario.HasLimitOrders
            ? LimitFillConventions.All
                .Select(convention => new LimitConventionOutcome(convention,
                    ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.NextBarOpenCloseMidpoint, convention,
                        StopMarketConventionOrNull(scenario), StopLimitConventionOrNull(scenario),
                        dayTimeInForceConvention: DayConventionOrNull(scenario), immediateOrCancelConvention: IocConventionOrNull(scenario))))
                .ToList()
            : [];
        var stopSensitivity = scenario.HasStopMarketOrders || scenario.HasStopLimitOrders
            ? ConventionFamily.All
                .Where(family => family.CanEvaluate(scenario))
                .Select(family => new ConventionFamilyOutcome(family, family.Evaluate(scenario)))
                .ToList()
            : [];
        var timeInForceSensitivity = scenario.HasDayOrders || scenario.HasImmediateOrCancelOrders
            ? ConventionFamily.All.Append(ConventionFamily.NautilusTraderVenueDay)
                .Where(family => family.CanEvaluate(scenario))
                .Select(family => new ConventionFamilyOutcome(family, family.Evaluate(scenario)))
                .ToList()
            : [];
        var sensitivityRate = nativeMaxParticipationRate > 0m ? nativeMaxParticipationRate : DefaultSensitivityParticipationRate;
        var liquiditySensitivity = scenario.HasOrdersAboveQuarterBarVolume || nativeMaxParticipationRate > 0m
            ? new (string Fill, string Liquidity, decimal? Rate)[]
                {
                    (BarFillConventions.NextBarOpenCloseMidpoint, BarLiquidityConventions.Unlimited, null),
                    (BarFillConventions.NextBarOpenCloseMidpoint, BarLiquidityConventions.NextBarParticipationCapRemainderExpires, sensitivityRate),
                    (BarFillConventions.SubmissionBarClose, BarLiquidityConventions.Unlimited, null),
                    (BarFillConventions.SubmissionBarClose, BarLiquidityConventions.LastPrintSizeThenOneTickThrough, null)
                }
                .Select(c => new LiquidityConventionOutcome(c.Fill, c.Liquidity, c.Rate,
                    ReferenceScenarioCalculator.Calculate(scenario, c.Fill, LimitConventionOrNull(scenario), StopMarketConventionOrNull(scenario),
                        StopLimitConventionOrNull(scenario), c.Liquidity, c.Rate, DayConventionOrNull(scenario), IocConventionOrNull(scenario))))
                .ToList()
            : [];
        return new CrossEngineCheckReport(scenario, entries, pair)
        {
            LimitConventionSensitivity = sensitivity,
            StopConventionSensitivity = stopSensitivity,
            LiquidityConventionSensitivity = liquiditySensitivity,
            TimeInForceConventionSensitivity = timeInForceSensitivity
        };
    }

    // The liquidity sensitivity holds limit and stop rules at Meridian's default (conservative) ones,
    // so only the market-order liquidity assumption varies between its outcomes.
    private static string? LimitConventionOrNull(EngineScenario scenario)
        => scenario.HasLimitOrders ? LimitFillConventions.OpenAtOrThroughElseTradeThrough : null;

    private static string? StopMarketConventionOrNull(EngineScenario scenario)
        => scenario.HasStopMarketOrders ? StopFillConventions.TouchAtStopGapAtOpen : null;

    private static string? StopLimitConventionOrNull(EngineScenario scenario)
        => scenario.HasStopLimitOrders ? StopFillConventions.TouchTriggerWorstInLimitThenOpenOrTradeThrough : null;

    // The limit and liquidity sensitivities hold time in force at Meridian's native rules too.
    private static string? DayConventionOrNull(EngineScenario scenario)
        => scenario.HasDayOrders ? TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission : null;

    private static string? IocConventionOrNull(EngineScenario scenario)
        => scenario.HasImmediateOrCancelOrders ? TimeInForceConventions.IocFirstBarAfterSubmissionThenCancel : null;

    private static CrossEngineCheckEntry Entry(EngineScenario scenario, EngineRunResult result,
        ExternalComponentDescriptor component, string runtime, TimeProvider clock)
    {
        CrossEngineReconciliation? check = null;
        if (result.Status == EngineRunStatus.Completed
            && result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.FillConvention, out var convention))
        {
            result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.LimitFillConvention, out var limitConvention);
            result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.StopMarketFillConvention, out var stopMarketConvention);
            result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.StopLimitFillConvention, out var stopLimitConvention);
            result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.BarLiquidityConvention, out var liquidityConvention);
            result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.DayTimeInForceConvention, out var dayConvention);
            result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.ImmediateOrCancelConvention, out var iocConvention);
            decimal? participationRate = result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.ParticipationRate, out var rateText)
                && CanonicalDecimal.TryParse(rateText, out var rate) ? rate : null;
            var reference = ReferenceScenarioCalculator.Calculate(scenario, convention, limitConvention, stopMarketConvention, stopLimitConvention,
                liquidityConvention, participationRate, dayConvention, iocConvention);
            if (reference.Status == EngineRunStatus.Completed)
                check = CrossEngineReconciler.Reconcile(reference, result);
        }

        var runId = $"{scenario.ScenarioId}.{component.Id}.{clock.GetUtcNow():yyyyMMddTHHmmssfffZ}";
        return new CrossEngineCheckEntry(result,
            EngineRunManifest.Create(runId, scenario, result, component, runtime, clock.GetUtcNow()), check);
    }

    /// <summary>Writes each manifest and the comparison as JSON files with atomic replacement.</summary>
    public static async Task<IReadOnlyList<string>> WriteEvidenceAsync(CrossEngineCheckReport report, string directory, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        Directory.CreateDirectory(directory);
        var written = new List<string>();
        foreach (var entry in report.Entries)
        {
            var path = Path.Combine(directory, $"manifest.{entry.Manifest.Engine.ComponentId}.json");
            await AtomicFileWriter.WriteAsync(path, ToJson(entry).ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct)
                .ConfigureAwait(false);
            written.Add(path);
        }

        if (report.NativeVersusNautilus is { } pair)
        {
            var path = Path.Combine(directory, "reconciliation.native-vs-nautilus.json");
            await AtomicFileWriter.WriteAsync(path, ToJson(pair).ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct)
                .ConfigureAwait(false);
            written.Add(path);
        }

        if (report.StopConventionSensitivity.Count > 0)
        {
            written.Add(await WriteFamilySensitivityAsync(report, report.StopConventionSensitivity, directory,
                "stop-convention-sensitivity.json", "meridian.stop-convention-sensitivity/v1", ct).ConfigureAwait(false));
        }

        if (report.TimeInForceConventionSensitivity.Count > 0)
        {
            written.Add(await WriteFamilySensitivityAsync(report, report.TimeInForceConventionSensitivity, directory,
                "time-in-force-convention-sensitivity.json", "meridian.time-in-force-convention-sensitivity/v1", ct).ConfigureAwait(false));
        }

        if (report.LiquidityConventionSensitivity.Count > 0)
        {
            var outcomes = new JsonArray();
            foreach (var outcome in report.LiquidityConventionSensitivity)
            {
                outcomes.Add(new JsonObject
                {
                    ["fillConvention"] = outcome.FillConvention,
                    ["barLiquidityConvention"] = outcome.BarLiquidityConvention,
                    ["participationRate"] = outcome.ParticipationRate is { } rate ? CanonicalDecimal.Format(rate) : null,
                    ["status"] = outcome.Reference.Status.ToString(),
                    ["resultContentHash"] = outcome.Reference.ContentHash(),
                    ["fills"] = Fills(outcome.Reference.Fills),
                    ["endingCash"] = Cash(outcome.Reference.EndingCash),
                    ["warnings"] = new JsonArray(outcome.Reference.Warnings.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()),
                    ["unsupported"] = new JsonArray(outcome.Reference.Unsupported.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray())
                });
            }

            var path = Path.Combine(directory, "liquidity-convention-sensitivity.json");
            var document = new JsonObject
            {
                ["schema"] = "meridian.liquidity-convention-sensitivity/v1",
                ["provenance"] = EngineRunResult.Provenance,
                ["scenarioId"] = report.Scenario.ScenarioId,
                ["scenarioContentHash"] = report.Scenario.ContentHash(),
                ["outcomes"] = outcomes
            };
            await AtomicFileWriter.WriteAsync(path, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct)
                .ConfigureAwait(false);
            written.Add(path);
        }

        if (report.LimitConventionSensitivity.Count > 0)
        {
            var sensitivity = new JsonArray();
            foreach (var outcome in report.LimitConventionSensitivity)
            {
                sensitivity.Add(new JsonObject
                {
                    ["limitFillConvention"] = outcome.LimitFillConvention,
                    ["status"] = outcome.Reference.Status.ToString(),
                    ["resultContentHash"] = outcome.Reference.ContentHash(),
                    ["fills"] = Fills(outcome.Reference.Fills),
                    ["endingCash"] = Cash(outcome.Reference.EndingCash),
                    ["warnings"] = new JsonArray(outcome.Reference.Warnings.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray())
                });
            }

            var path = Path.Combine(directory, "limit-convention-sensitivity.json");
            var document = new JsonObject
            {
                ["schema"] = "meridian.limit-convention-sensitivity/v1",
                ["provenance"] = EngineRunResult.Provenance,
                ["scenarioId"] = report.Scenario.ScenarioId,
                ["scenarioContentHash"] = report.Scenario.ContentHash(),
                ["marketFillConvention"] = BarFillConventions.NextBarOpenCloseMidpoint,
                ["outcomes"] = sensitivity
            };
            await AtomicFileWriter.WriteAsync(path, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct)
                .ConfigureAwait(false);
            written.Add(path);
        }

        return written;
    }

    private static JsonObject ToJson(CrossEngineCheckEntry entry)
    {
        var m = entry.Manifest;
        var fills = Fills(entry.Result.Fills);

        return new JsonObject
        {
            ["schema"] = m.Schema,
            ["provenance"] = EngineRunResult.Provenance,
            ["runId"] = m.RunId,
            ["scenario"] = new JsonObject
            {
                ["id"] = m.ScenarioId,
                ["version"] = m.ScenarioVersion,
                ["contentHash"] = m.ScenarioContentHash,
                ["synthetic"] = m.SyntheticData,
                ["dataProvenance"] = m.DataProvenance,
                ["instrument"] = m.InstrumentSymbol,
                ["canonicalSecurityId"] = m.CanonicalSecurityId,
                ["currency"] = m.Currency,
                ["startingCash"] = CanonicalDecimal.Format(m.StartingCash),
                ["from"] = m.SimulationFrom.ToString("yyyy-MM-dd"),
                ["to"] = m.SimulationTo.ToString("yyyy-MM-dd")
            },
            ["engine"] = new JsonObject
            {
                ["componentId"] = m.Engine.ComponentId,
                ["version"] = m.Engine.EngineVersion,
                ["adapterVersion"] = m.Engine.AdapterVersion,
                ["license"] = m.Component.License,
                ["mechanism"] = m.Component.Mechanism.ToString(),
                ["upstream"] = m.Component.UpstreamRepository
            },
            ["effectiveAssumptions"] = new JsonObject(m.EffectiveAssumptions.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(p.Value)))),
            ["assumptionsHash"] = m.AssumptionsHash,
            ["reproducibilityKey"] = m.ReproducibilityKey,
            ["status"] = m.Status.ToString(),
            ["resultContentHash"] = m.ResultContentHash,
            ["fills"] = fills,
            ["endingCash"] = Cash(entry.Result.EndingCash),
            ["warnings"] = new JsonArray(m.Warnings.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()),
            ["unsupported"] = new JsonArray(m.Unsupported.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()),
            ["errors"] = new JsonArray(m.Errors.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()),
            ["againstReference"] = entry.AgainstReference is { } check ? ToJson(check) : null,
            ["runtime"] = m.RuntimeEnvironment,
            ["recordedAtUtc"] = m.RecordedAtUtc.ToString("O")
        };
    }

    private static async Task<string> WriteFamilySensitivityAsync(CrossEngineCheckReport report, IReadOnlyList<ConventionFamilyOutcome> sensitivity,
        string directory, string fileName, string schema, CancellationToken ct)
    {
        var outcomes = new JsonArray();
        foreach (var outcome in sensitivity)
        {
            outcomes.Add(new JsonObject
            {
                ["family"] = outcome.Family.Name,
                ["effectiveAssumptions"] = new JsonObject(outcome.Reference.EffectiveAssumptions.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(p.Value)))),
                ["status"] = outcome.Reference.Status.ToString(),
                ["resultContentHash"] = outcome.Reference.ContentHash(),
                ["fills"] = Fills(outcome.Reference.Fills),
                ["endingCash"] = Cash(outcome.Reference.EndingCash),
                ["warnings"] = new JsonArray(outcome.Reference.Warnings.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray())
            });
        }

        var path = Path.Combine(directory, fileName);
        var document = new JsonObject
        {
            ["schema"] = schema,
            ["provenance"] = EngineRunResult.Provenance,
            ["scenarioId"] = report.Scenario.ScenarioId,
            ["scenarioContentHash"] = report.Scenario.ContentHash(),
            ["marketFillConvention"] = BarFillConventions.NextBarOpenCloseMidpoint,
            ["outcomes"] = outcomes
        };
        await AtomicFileWriter.WriteAsync(path, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct)
            .ConfigureAwait(false);
        return path;
    }

    private static JsonArray Fills(IReadOnlyList<NormalizedFill> source)
    {
        var fills = new JsonArray();
        foreach (var fill in source)
        {
            fills.Add(new JsonObject
            {
                ["submittedBarIndex"] = fill.SubmittedBarIndex,
                ["orderType"] = fill.OrderType.ToString().ToLowerInvariant(),
                ["limitPrice"] = fill.LimitPrice is { } limit ? CanonicalDecimal.Format(limit) : null,
                ["stopPrice"] = fill.StopPrice is { } stop ? CanonicalDecimal.Format(stop) : null,
                ["timeInForce"] = fill.OrderType == ScenarioOrderType.Market ? null : fill.TimeInForce switch
                {
                    ScenarioTimeInForce.Day => "day",
                    ScenarioTimeInForce.ImmediateOrCancel => "ioc",
                    _ => "gtc"
                },
                ["side"] = fill.Side.ToString().ToLowerInvariant(),
                ["quantity"] = CanonicalDecimal.Format(fill.Quantity),
                ["price"] = CanonicalDecimal.Format(fill.Price),
                ["fee"] = CanonicalDecimal.Format(fill.Fee),
                ["feeCurrency"] = fill.FeeCurrency,
                ["eventTimeUtc"] = fill.EventTimeUtc?.ToString("O")
            });
        }

        return fills;
    }

    private static JsonObject Cash(IReadOnlyDictionary<string, decimal> cash)
        => new(cash.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(CanonicalDecimal.Format(p.Value)))));

    private static JsonObject ToJson(CrossEngineReconciliation reconciliation)
    {
        var discrepancies = new JsonArray();
        foreach (var d in reconciliation.Discrepancies)
        {
            discrepancies.Add(new JsonObject
            {
                ["category"] = d.Category.ToString(),
                ["subject"] = d.Subject,
                ["left"] = d.Left,
                ["right"] = d.Right,
                ["difference"] = d.Difference is { } diff ? CanonicalDecimal.Format(diff) : null,
                ["attributedTo"] = d.AttributedTo
            });
        }

        return new JsonObject
        {
            ["left"] = reconciliation.Left.ToString(),
            ["right"] = reconciliation.Right.ToString(),
            ["bothCompleted"] = reconciliation.BothCompleted,
            ["assumptionsComparable"] = reconciliation.AssumptionsComparable,
            ["agrees"] = reconciliation.Agrees,
            ["unexplainedCount"] = reconciliation.Unexplained.Count,
            ["discrepancies"] = discrepancies
        };
    }
}
