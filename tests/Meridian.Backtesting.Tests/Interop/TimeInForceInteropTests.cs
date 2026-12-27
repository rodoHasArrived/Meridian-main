using FluentAssertions;
using Meridian.Backtesting.Interop;
using Meridian.Backtesting.Sdk;
using Xunit;

namespace Meridian.Backtesting.Tests.Interop;

/// <summary>
/// Day and immediate-or-cancel orders across the reference calculation, the native engine, the
/// NautilusTrader worker protocol and the reconciler, on <see cref="SyntheticEngineScenarios.TimeInForceLadder"/>.
/// Expected values are worked out by hand from the bars in <see cref="SyntheticEngineScenarios.LimitLadder"/>.
/// </summary>
public sealed class TimeInForceInteropTests
{
    private static readonly EngineScenario Ladder = SyntheticEngineScenarios.TimeInForceLadder();

    private static EngineRunResult Reference(EngineScenario scenario, string fill, string limit, string stop, string? day, string? ioc)
        => ReferenceScenarioCalculator.Calculate(scenario, fill, limit, stop, dayTimeInForceConvention: day, immediateOrCancelConvention: ioc);

    private static EngineRunResult ConservativeReference(EngineScenario scenario) => Reference(scenario, BarFillConventions.NextBarOpenCloseMidpoint,
        LimitFillConventions.OpenAtOrThroughElseTradeThrough, StopFillConventions.TouchAtStopGapAtOpen,
        TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission, TimeInForceConventions.IocFirstBarAfterSubmissionThenCancel);

    private static EngineRunResult NautilusReference(EngineScenario scenario) => Reference(scenario, BarFillConventions.SubmissionBarClose,
        LimitFillConventions.MarketableAtSubmissionElseTouchAtLimit, StopFillConventions.TouchAtStopGapAtOpen,
        TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission, TimeInForceConventions.IocAtSubmissionCloseThenCancel);

    private static (decimal Price, int Bar)? FillOf(EngineRunResult result, EngineScenario scenario, ScenarioOrderSide side, ScenarioOrderType type,
        decimal price, ScenarioTimeInForce tif)
    {
        var fill = result.Fills.SingleOrDefault(f => f.Side == side && f.OrderType == type && f.TimeInForce == tif
            && (type == ScenarioOrderType.StopMarket ? f.StopPrice == price : f.LimitPrice == price));
        return fill is null ? null : (fill.Price, scenario.Bars.ToList().FindIndex(b => b.CloseTimeUtc == fill.EventTimeUtc));
    }

    // ---- Scenario contract ------------------------------------------------------------------

    [Fact]
    public void Scenario_IsValidAndHashesTimeInForce_WhileGtcScenariosKeepTheirEarlierHash()
    {
        Ladder.Validate().Should().BeEmpty();
        Ladder.HasDayOrders.Should().BeTrue();
        Ladder.HasImmediateOrCancelOrders.Should().BeTrue();

        // The same orders as good-til-cancelled are a different scenario.
        var asGtc = Ladder with { Orders = Ladder.Orders.Select(o => o with { TimeInForce = ScenarioTimeInForce.GoodTilCancelled }).ToList() };
        asGtc.ContentHash().Should().NotBe(Ladder.ContentHash());

        SyntheticEngineScenarios.LimitLadder().HasDayOrders.Should().BeFalse();
    }

    [Theory]
    // Hashes computed on origin/main 518d72c6 before ScheduledOrder had a time-in-force field.
    [InlineData("round-trip", "7ce6f8bc4ad5b6bd9b15cd56ac13556c14cabc7d02f275498165ad4feda934eb")]
    [InlineData("limit-ladder", "11052d40ba878e890609a442471a8c318637631c67d1fe87d835973407f56e4b")]
    [InlineData("stop-market-ladder", "3cdcadff862d9692aa4e66c30741985201ae83777141c8fc7559e4e25ef6f99f")]
    [InlineData("stop-limit-ladder", "12a16c5490f5493d95e8fc2fa140e989accd98e1b59aee186a862aa99aaac662")]
    [InlineData("thin-liquidity", "d027dd79b87bb030f118fee64dac5ed1590c41d04dd7783af387d3a1c9aede9a")]
    public void Scenario_GoodTilCancelledScenariosKeepTheHashTheyHadBeforeTimeInForceExisted(string name, string hash)
        => SyntheticEngineScenarios.ByName[name]().ContentHash().Should().Be(hash);

    [Fact]
    public void Scenario_RefusesTimeInForceThatNoEngineRuleCovers()
    {
        var bad = Ladder with
        {
            Orders =
            [
                new ScheduledOrder(0, ScenarioOrderSide.Buy, 300m),
                new ScheduledOrder(0, ScenarioOrderSide.Buy, 10m, TimeInForce: ScenarioTimeInForce.Day),
                new ScheduledOrder(0, ScenarioOrderSide.Buy, 10m, ScenarioOrderType.StopMarket, StopPrice: 101.20m, TimeInForce: ScenarioTimeInForce.ImmediateOrCancel),
                new ScheduledOrder(0, ScenarioOrderSide.Buy, 10m, ScenarioOrderType.StopLimit, 101.40m, 101.20m, ScenarioTimeInForce.Day),
                new ScheduledOrder(0, ScenarioOrderSide.Buy, 10m, ScenarioOrderType.Limit, 99.00m, TimeInForce: (ScenarioTimeInForce)9)
            ]
        };

        var problems = string.Join(" | ", bad.Validate());

        problems.Should().Contain("Market order cannot be a day order");
        problems.Should().Contain("StopMarket order cannot be immediate-or-cancel");
        problems.Should().Contain("StopLimit order cannot be a day order");
        problems.Should().Contain("time in force 9 is not defined");
    }

    [Fact]
    public void Scenario_RefusesOrdersThatDifferOnlyInTimeInForce_BecauseTheirFillsCouldNotBeToldApart()
    {
        var clash = Ladder with
        {
            Orders =
            [
                new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.Limit, 99.80m),
                new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m, ScenarioOrderType.Limit, 99.80m, TimeInForce: ScenarioTimeInForce.Day)
            ]
        };

        clash.Validate().Should().ContainSingle(p => p.Contains("differ only in time in force"));
    }

    // ---- LEAN DayTimeInForce port, with LEAN's own test cases ---------------------------------

    private static DateTimeOffset NewYork(int y, int m, int d, int h, int min)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var local = new DateTime(y, m, d, h, min, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    // US equity session closes around LEAN's test dates, including the 2016-11-25 13:00 early close.
    private static readonly IReadOnlyList<DateTimeOffset> Closes =
    [
        NewYork(2016, 11, 23, 16, 0), NewYork(2016, 11, 25, 13, 0), NewYork(2016, 11, 28, 16, 0),
        NewYork(2018, 4, 26, 16, 0), NewYork(2018, 4, 27, 16, 0), NewYork(2018, 4, 30, 16, 0)
    ];

    [Fact]
    public void LeanDayRule_EquityOrderExpiresAtMarketClose()
    {
        // LEAN DayTimeInForceEquityOrderExpiresAtMarketClose: placed 10:00, not expired at 15:59:59, expired at 16:00.
        var placed = NewYork(2018, 4, 27, 10, 0);
        LeanDayTimeInForceRule.IsOrderExpired(ScenarioInstrumentKind.Equity, placed, placed, Closes).Should().BeFalse();
        LeanDayTimeInForceRule.IsOrderExpired(ScenarioInstrumentKind.Equity, placed, placed.AddHours(6).AddSeconds(-1), Closes).Should().BeFalse();
        LeanDayTimeInForceRule.IsOrderExpired(ScenarioInstrumentKind.Equity, placed, placed.AddHours(6), Closes).Should().BeTrue();
    }

    [Theory]
    // LEAN DayTimeInForceEquityMarketOnCloseOrderExpiresAtEndOfCloseDay's close column: same day, early close, after the close.
    [InlineData(2018, 4, 27, 10, 0, 2018, 4, 27, 16)]
    [InlineData(2016, 11, 25, 10, 0, 2016, 11, 25, 13)]
    [InlineData(2018, 4, 27, 16, 30, 2018, 4, 30, 16)]
    // GetNextMarketClose is non-inclusive: an order placed exactly at a close belongs to the next session.
    [InlineData(2018, 4, 27, 16, 0, 2018, 4, 30, 16)]
    public void LeanDayRule_EquityExpiryIsTheFirstSessionCloseStrictlyAfterPlacement(int y, int m, int d, int h, int min, int ey, int em, int ed, int eh)
        => LeanDayTimeInForceRule.ExpiresAtUtc(ScenarioInstrumentKind.Equity, NewYork(y, m, d, h, min), Closes)
            .Should().Be(NewYork(ey, em, ed, eh, 0));

    [Fact]
    public void LeanDayRule_CryptoOrderExpiresAtMidnightUtc()
    {
        // LEAN DayTimeInForceCryptoOrderExpiresAtMidnightUtc: placed 10:00 UTC, expired 14 hours later.
        var placed = new DateTimeOffset(2018, 4, 27, 10, 0, 0, TimeSpan.Zero);
        LeanDayTimeInForceRule.IsOrderExpired(ScenarioInstrumentKind.Crypto, placed, placed.AddHours(14).AddSeconds(-1), []).Should().BeFalse();
        LeanDayTimeInForceRule.IsOrderExpired(ScenarioInstrumentKind.Crypto, placed, placed.AddHours(14), []).Should().BeTrue();
    }

    [Fact]
    public void LeanDayRule_IsCataloguedAsAModifiedApachePortPinnedToTheInspectedCommit()
    {
        var component = ExternalComponentCatalog.All.Single(c => c.Id == "quantconnect.lean.day-time-in-force");

        component.UpstreamPath.Should().Be("Common/Orders/TimeInForces/DayTimeInForce.cs");
        component.UpstreamCommit.Should().Be("ae2f7e1d9e381c3b77f0506757271d1f6d4bcaaf");
        component.License.Should().Be("Apache-2.0");
        component.Mechanism.Should().Be(ExternalIntegrationMechanism.SelectiveSourcePort);
        component.ModifiedByMeridian.Should().BeTrue();
        component.RequiresOperatorInstall.Should().BeFalse();
    }

    [Fact]
    public void LeanDayRule_NoLaterSessionMeansNoExpiryWithinTheData()
        => LeanDayTimeInForceRule.ExpiresAtUtc(ScenarioInstrumentKind.Equity, NewYork(2018, 4, 30, 16, 0), Closes).Should().BeNull();

    [Fact]
    public void DayConvention_OnDailyBarsAnOrderPlacedAtACloseWorksThroughTheNextBarOnly()
    {
        TimeInForceConventions.LastEligibleBarForDayOrder(TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission, Ladder, 0)
            .Should().Be(1);
        TimeInForceConventions.LastEligibleBarForDayOrder(TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission, Ladder, 5)
            .Should().Be(5, "no later session exists, so the order cannot fill anyway");
        TimeInForceConventions.LastEligibleBarForDayOrder(TimeInForceConventions.DayNotExpiredByVenue, Ladder, 0).Should().Be(5);
    }

    // ---- Reference calculation ---------------------------------------------------------------

    [Fact]
    public void Reference_RefusesDayAndIocOrdersWithoutNamedConventions()
    {
        Reference(Ladder, BarFillConventions.NextBarOpenCloseMidpoint, LimitFillConventions.TouchAtLimit, StopFillConventions.TouchAtStopGapAtOpen,
                null, TimeInForceConventions.IocFirstBarAfterSubmissionThenCancel)
            .Unsupported.Should().ContainSingle(u => u.Contains("day time-in-force convention"));
        Reference(Ladder, BarFillConventions.NextBarOpenCloseMidpoint, LimitFillConventions.TouchAtLimit, StopFillConventions.TouchAtStopGapAtOpen,
                TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission, "ioc-whenever")
            .Unsupported.Should().ContainSingle(u => u.Contains("immediate-or-cancel convention"));
    }

    [Fact]
    public void Reference_MeridianConservativeConventionsMatchHandCalculation()
    {
        var result = ConservativeReference(Ladder);

        result.Status.Should().Be(EngineRunStatus.Completed);
        // Day buy @ 99.80: bar 1 only touches it (no trade-through) and it expires before bar 3 trades through.
        FillOf(result, Ladder, ScenarioOrderSide.Buy, ScenarioOrderType.Limit, 99.80m, ScenarioTimeInForce.Day).Should().BeNull();
        FillOf(result, Ladder, ScenarioOrderSide.Sell, ScenarioOrderType.Limit, 101.50m, ScenarioTimeInForce.Day).Should().BeNull();
        FillOf(result, Ladder, ScenarioOrderSide.Buy, ScenarioOrderType.StopMarket, 101.20m, ScenarioTimeInForce.Day).Should().Be((101.20m, 1));
        FillOf(result, Ladder, ScenarioOrderSide.Sell, ScenarioOrderType.StopMarket, 99.50m, ScenarioTimeInForce.Day).Should().BeNull();
        // IOC orders are judged on bar 1: buy 100.60 is traded through (fills at the limit), sell 100.80 likewise.
        FillOf(result, Ladder, ScenarioOrderSide.Buy, ScenarioOrderType.Limit, 100.60m, ScenarioTimeInForce.ImmediateOrCancel).Should().Be((100.60m, 1));
        FillOf(result, Ladder, ScenarioOrderSide.Buy, ScenarioOrderType.Limit, 99.50m, ScenarioTimeInForce.ImmediateOrCancel).Should().BeNull();
        FillOf(result, Ladder, ScenarioOrderSide.Sell, ScenarioOrderType.Limit, 100.80m, ScenarioTimeInForce.ImmediateOrCancel).Should().Be((100.80m, 1));
        // 100,000 − (30,240 + 3) − (10,120 + 1) − (10,060 + 1) + (10,080 − 1)
        result.EndingCash["USD"].Should().Be(59_654m);
        result.Positions["SYNTH"].Should().Be(400m);
        result.EffectiveAssumptions[EngineAssumptionKeys.DayTimeInForceConvention].Should().Be(TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission);
        result.EffectiveAssumptions[EngineAssumptionKeys.ImmediateOrCancelConvention].Should().Be(TimeInForceConventions.IocFirstBarAfterSubmissionThenCancel);
        result.Warnings.Should().Contain(w => w.Contains("99.8") && w.Contains("day order that expired after bar 1"));
        result.Warnings.Should().Contain(w => w.Contains("99.5") && w.Contains("immediate-or-cancel, does not fill on bar 1"));
    }

    [Fact]
    public void Reference_NautilusConventionsMatchHandCalculation()
    {
        var result = NautilusReference(Ladder);

        result.Status.Should().Be(EngineRunStatus.Completed);
        FillOf(result, Ladder, ScenarioOrderSide.Buy, ScenarioOrderType.Limit, 99.80m, ScenarioTimeInForce.Day).Should().Be((99.80m, 1));
        FillOf(result, Ladder, ScenarioOrderSide.Sell, ScenarioOrderType.Limit, 101.50m, ScenarioTimeInForce.Day).Should().BeNull();
        FillOf(result, Ladder, ScenarioOrderSide.Buy, ScenarioOrderType.StopMarket, 101.20m, ScenarioTimeInForce.Day).Should().Be((101.20m, 1));
        // IOC at submission: the 100.60 buy is marketable against the 100.50 close and fills there; the others are cancelled at once.
        FillOf(result, Ladder, ScenarioOrderSide.Buy, ScenarioOrderType.Limit, 100.60m, ScenarioTimeInForce.ImmediateOrCancel).Should().Be((100.50m, 0));
        FillOf(result, Ladder, ScenarioOrderSide.Sell, ScenarioOrderType.Limit, 100.80m, ScenarioTimeInForce.ImmediateOrCancel).Should().BeNull();
        // 100,000 − (30,150 + 3) − (9,980 + 1) − (10,120 + 1) − (10,050 + 1)
        result.EndingCash["USD"].Should().Be(39_694m);
        result.Positions["SYNTH"].Should().Be(600m);
        result.Warnings.Should().Contain(w => w.Contains("100.8") && w.Contains("cancelled at submission"));
    }

    [Fact]
    public void Reference_LeavingDayOrdersToNautilusTradersVenueTurnsThemIntoGoodTilCancelledFills()
    {
        var venueOnly = Reference(Ladder, BarFillConventions.SubmissionBarClose, LimitFillConventions.MarketableAtSubmissionElseTouchAtLimit,
            StopFillConventions.TouchAtStopGapAtOpen, TimeInForceConventions.DayNotExpiredByVenue, TimeInForceConventions.IocAtSubmissionCloseThenCancel);
        var adapter = NautilusReference(Ladder);

        // The day sell @ 101.50 fills when bar 2 opens at it, and the day stop sell @ 99.50 when bar 3's low reaches it.
        FillOf(venueOnly, Ladder, ScenarioOrderSide.Sell, ScenarioOrderType.Limit, 101.50m, ScenarioTimeInForce.Day).Should().Be((101.50m, 2));
        FillOf(venueOnly, Ladder, ScenarioOrderSide.Sell, ScenarioOrderType.StopMarket, 99.50m, ScenarioTimeInForce.Day).Should().Be((99.50m, 3));
        // + (10,150 − 1) + (9,950 − 1)
        venueOnly.EndingCash["USD"].Should().Be(adapter.EndingCash["USD"] + 20_098m);

        var reconciliation = CrossEngineReconciler.Reconcile(adapter, venueOnly);
        reconciliation.Unexplained.Should().BeEmpty();
        reconciliation.Discrepancies.Where(d => d.Category == EngineDiscrepancyCategory.ExtraFill)
            .Should().HaveCount(2).And.OnlyContain(d => d.AttributedTo == EngineAssumptionKeys.DayTimeInForceConvention);
    }

    [Fact]
    public void Reference_GtcVersionOfTheLadderFillsTheOrdersDayExpiryCuts()
    {
        var gtc = Ladder with
        {
            Orders = Ladder.Orders.Where(o => o.TimeInForce == ScenarioTimeInForce.Day || o.Type == ScenarioOrderType.Market)
                .Select(o => o with { TimeInForce = ScenarioTimeInForce.GoodTilCancelled }).ToList()
        };
        var result = Reference(gtc, BarFillConventions.NextBarOpenCloseMidpoint, LimitFillConventions.OpenAtOrThroughElseTradeThrough,
            StopFillConventions.TouchAtStopGapAtOpen, null, null);

        // Without expiry the conservative buy @ 99.80 fills when bar 3 trades through it.
        FillOf(result, gtc, ScenarioOrderSide.Buy, ScenarioOrderType.Limit, 99.80m, ScenarioTimeInForce.GoodTilCancelled).Should().Be((99.80m, 3));
        result.EffectiveAssumptions.Should().NotContainKey(EngineAssumptionKeys.DayTimeInForceConvention);
    }

    // ---- Native engine ----------------------------------------------------------------------

    [Fact]
    public async Task NativeEngine_AgreesExactlyWithTheExpectationForItsDeclaredConventions()
    {
        var native = await NativeScenarioRunner.RunAsync(Ladder, FillConservatism.Conservative);

        native.Status.Should().Be(EngineRunStatus.Completed, string.Join("; ", native.Errors.Concat(native.Unsupported)));
        native.EffectiveAssumptions[EngineAssumptionKeys.DayTimeInForceConvention].Should().Be(TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission);
        native.EffectiveAssumptions[EngineAssumptionKeys.ImmediateOrCancelConvention].Should().Be(TimeInForceConventions.IocFirstBarAfterSubmissionThenCancel);
        var reconciliation = CrossEngineReconciler.Reconcile(ConservativeReference(Ladder), native);
        reconciliation.Agrees.Should().BeTrue(string.Join("; ", reconciliation.Discrepancies.Select(d => $"{d.Category} {d.Subject} {d.Left}→{d.Right}")));
        native.Warnings.Should().Contain(w => w.Contains("99.8") && w.Contains("before the day order expired"));
        native.Warnings.Should().Contain(w => w.Contains("99.5") && w.Contains("immediate-or-cancel remainder was cancelled"));
    }

    [Fact]
    public async Task NativeEngine_OptimisticModeAgreesWithItsConventions()
    {
        var native = await NativeScenarioRunner.RunAsync(Ladder, FillConservatism.Optimistic);
        var reference = Reference(Ladder, BarFillConventions.NextBarOpenCloseMidpoint, LimitFillConventions.TouchAtLimit,
            StopFillConventions.TouchTriggerBarMidpoint, TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission,
            TimeInForceConventions.IocFirstBarAfterSubmissionThenCancel);

        CrossEngineReconciler.Reconcile(reference, native).Agrees.Should().BeTrue();
        // 100,000 − 30,243 − (9,980 + 1) − (10,080 + 1) − (10,060 + 1) + (10,080 − 1)
        native.EndingCash["USD"].Should().Be(49_713m);
    }

    [Fact]
    public async Task NativeEngine_GtcScenariosDeclareNoTimeInForceConvention_SoEarlierEvidenceKeepsItsAssumptionHash()
    {
        var native = await NativeScenarioRunner.RunAsync(SyntheticEngineScenarios.LimitLadder(), FillConservatism.Conservative);

        native.EffectiveAssumptions.Should().NotContainKeys(EngineAssumptionKeys.DayTimeInForceConvention, EngineAssumptionKeys.ImmediateOrCancelConvention);
        native.EffectiveAssumptions["meridian.limitTimeInForce"].Should().Be(nameof(TimeInForce.GoodTilCancelled));
    }

    // ---- NautilusTrader worker protocol -------------------------------------------------------

    private static NautilusWorkerClient Client() => new(new NautilusWorkerOptions { WorkerScriptPath = "unused" });

    [Fact]
    public void Worker_RequestCarriesEachOrdersTimeInForce()
    {
        var json = NautilusWorkerClient.BuildRequest(Ladder);

        json.Should().Contain("\"limitPrice\":\"99.8\",\"timeInForce\":\"day\"");
        json.Should().Contain("\"stopPrice\":\"101.2\",\"timeInForce\":\"day\"");
        json.Should().Contain("\"limitPrice\":\"100.6\",\"timeInForce\":\"ioc\"");
    }

    [Fact]
    public void Worker_DayOrdersOnIntradayBarsAreRefusedBeforeAnyProcessStarts()
    {
        var minuteBars = Ladder.Bars.Select((b, i) => b with { CloseTimeUtc = Ladder.Bars[0].CloseTimeUtc.AddMinutes(i) }).ToList();
        var intraday = Ladder with { Bars = minuteBars };

        NautilusWorkerClient.UnsupportedFeatures(intraday).Should().Contain(u => u.Contains("Day orders need one bar per session"));
    }

    private static string Document(string fills, string? dayModel = "adapter-cancels-after-first-session-bar-after-submission",
        string? iocModel = "venue-at-submission-against-last-close-then-cancel")
        => """{"schema":"meridian.engine-run-result/v1","status":"completed","engine":{"name":"nautilus_trader","version":"1.231.0","adapterVersion":"1.4.0"},"errors":[],"warnings":[],"unsupported":[],"fills":"""
           + fills
           + ""","endingCash":{"USD":"39694"},"positions":[{"symbol":"SYNTH","quantity":"600"}],"effectiveAssumptions":{"accountType":"CASH","fillTiming":"submitted-on-bar-close-fills-at-close","effectiveFeePerUnit":"0.01","slippageProbability":"0","omsType":"NETTING","barExecution":true,"randomSeed":0,"limitFillModel":"l1-bar-marketable-at-submission-close-else-touch-at-limit","probFillOnLimit":"1","liquidityConsumption":false,"barAdaptiveHighLowOrdering":false,"limitTimeInForce":"day,ioc","stopMarketFillModel":"l1-bar-touch-at-stop-gap-at-open","stopTriggerType":"LAST_PRICE","rejectStopOrders":true"""
           + (dayModel is null ? string.Empty : $",\"dayExpiryModel\":\"{dayModel}\",\"venueDayExpiry\":\"none-observed-1.231.0\"")
           + (iocModel is null ? string.Empty : $",\"iocModel\":\"{iocModel}\"")
           + "}}";

    private static string Fill(string id, int bar, string side, string type, string tif, string price, string nanosClose, string? limit = null, string? stop = null)
        => $$"""{"clientOrderId":"O-{{id}}","tradeId":"T-{{id}}","barIndex":{{bar}},"orderType":"{{type}}","timeInForce":"{{tif}}","limitPrice":{{(limit is null ? "null" : $"\"{limit}\"")}},"stopPrice":{{(stop is null ? "null" : $"\"{stop}\"")}},"liquiditySide":"taker","eventTimeUtcNanos":"{{nanosClose}}","side":"{{side}}","quantity":"{{(type == "market" ? "300" : "100")}}","price":"{{price}}","fee":"{{(type == "market" ? "3" : "1")}}","feeCurrency":"USD"}""";

    private static string Nanos(int bar) => (Ladder.Bars[bar].CloseTimeUtc.ToUnixTimeMilliseconds() * 1_000_000L).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string NautilusFills(string? dayBuyBar = null, string? iocBar = null)
        => "[" + string.Join(",",
            Fill("1", 0, "buy", "market", "gtc", "100.5", Nanos(0)),
            Fill("2", 0, "buy", "limit", "day", "99.8", dayBuyBar ?? Nanos(1), limit: "99.80"),
            Fill("3", 0, "buy", "stop_market", "day", "101.2", Nanos(1), stop: "101.20"),
            Fill("4", 0, "buy", "limit", "ioc", "100.5", iocBar ?? Nanos(0), limit: "100.60")) + "]";

    [Fact]
    public void Worker_ResultMapsToNamedConventionsAndMatchesTheIndependentExpectation()
    {
        var result = Client().Interpret(Ladder, "1.231.0", new WorkerProcessOutcome(true, 0, Document(NautilusFills()), string.Empty, false, null));

        result.Status.Should().Be(EngineRunStatus.Completed, string.Join("; ", result.Errors));
        result.EffectiveAssumptions[EngineAssumptionKeys.DayTimeInForceConvention].Should().Be(TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission);
        result.EffectiveAssumptions[EngineAssumptionKeys.ImmediateOrCancelConvention].Should().Be(TimeInForceConventions.IocAtSubmissionCloseThenCancel);
        result.Fills.Should().Contain(f => f.TimeInForce == ScenarioTimeInForce.ImmediateOrCancel && f.Price == 100.50m);
        CrossEngineReconciler.Reconcile(NautilusReference(Ladder), result).Agrees.Should().BeTrue();
    }

    [Fact]
    public void Worker_UndeclaredOrDifferentExpiryMechanismsNeverLookComparable()
    {
        var noModels = Client().Interpret(Ladder, "1.231.0",
            new WorkerProcessOutcome(true, 0, Document(NautilusFills(), dayModel: null, iocModel: "something-else"), string.Empty, false, null));

        noModels.EffectiveAssumptions[EngineAssumptionKeys.DayTimeInForceConvention].Should().Be("unknown");
        noModels.EffectiveAssumptions[EngineAssumptionKeys.ImmediateOrCancelConvention].Should().Be("unknown");
        CrossEngineReconciler.Reconcile(NautilusReference(Ladder), noModels).AssumptionsComparable.Should().BeFalse();
    }

    [Theory]
    [InlineData("invalid", null)]
    [InlineData("0", null)]
    [InlineData(null, "invalid")]
    [InlineData(null, "0")]
    public void Worker_RejectsUnverifiableOrPrematureTimedFills(string? day, string? ioc)
    {
        var result = Client().Interpret(Ladder, "1.231.0",
            new WorkerProcessOutcome(true, 0, Document(NautilusFills(day, ioc)), string.Empty, false, null));

        result.Status.Should().Be(EngineRunStatus.Failed);
        result.Errors.Should().Contain(e => e.Contains("valid timestamp at or after submission"));
    }

    [Fact]
    public void Worker_AFillAfterADayOrdersSessionEndedIsRefused_NotReported()
    {
        // The day buy reported on bar 3: the order had expired after bar 1.
        var late = Client().Interpret(Ladder, "1.231.0",
            new WorkerProcessOutcome(true, 0, Document(NautilusFills(dayBuyBar: Nanos(3))), string.Empty, false, null));

        late.Status.Should().Be(EngineRunStatus.Failed);
        late.Errors.Should().ContainSingle(e => e.Contains("Day order is stamped after bar 1's close"));
    }

    [Fact]
    public void Worker_AFillForAnOrderWithTheWrongTimeInForceMatchesNoScheduledOrder()
    {
        var wrong = NautilusFills().Replace("\"orderType\":\"limit\",\"timeInForce\":\"ioc\"", "\"orderType\":\"limit\",\"timeInForce\":\"gtc\"");
        var result = Client().Interpret(Ladder, "1.231.0", new WorkerProcessOutcome(true, 0, Document(wrong), string.Empty, false, null));

        result.Status.Should().Be(EngineRunStatus.Failed);
        result.Errors.Should().ContainSingle(e => e.Contains("does not match any scheduled order"));
    }

    // ---- Cross-engine reconciliation and the operator workflow -----------------------------

    [Fact]
    public async Task NativeVersusNautilus_EveryDifferenceIsAttributedToADeclaredAssumption()
    {
        var native = await NativeScenarioRunner.RunAsync(Ladder, FillConservatism.Conservative);
        var nautilus = Client().Interpret(Ladder, "1.231.0", new WorkerProcessOutcome(true, 0, Document(NautilusFills()), string.Empty, false, null));

        var reconciliation = CrossEngineReconciler.Reconcile(native, nautilus);

        reconciliation.Unexplained.Should().BeEmpty();
        reconciliation.AssumptionsComparable.Should().BeFalse();
        // The IOC sell fills on native bar 1 and is cancelled at submission on NautilusTrader: the IOC rule, not the price rule.
        reconciliation.Discrepancies.Should().Contain(d => d.Category == EngineDiscrepancyCategory.MissingFill
            && d.Subject.StartsWith("immediate-or-cancel limit sell @ 100.8", StringComparison.Ordinal)
            && d.AttributedTo == EngineAssumptionKeys.ImmediateOrCancelConvention);
        // The IOC buy fills on both, a bar apart.
        reconciliation.Discrepancies.Should().Contain(d => d.Category == EngineDiscrepancyCategory.FillTime
            && d.Subject.StartsWith("immediate-or-cancel limit buy @ 100.6", StringComparison.Ordinal)
            && d.AttributedTo == EngineAssumptionKeys.ImmediateOrCancelConvention);
        // Both expire day orders the same way, so the day buy's difference is the touch-versus-trade-through price rule.
        reconciliation.Discrepancies.Should().Contain(d => d.Category == EngineDiscrepancyCategory.ExtraFill
            && d.Subject.StartsWith("day limit buy @ 99.8", StringComparison.Ordinal)
            && d.AttributedTo == EngineAssumptionKeys.LimitFillConvention);
    }

    [Fact]
    public async Task CrossEngineCheck_ReportsTimeInForceSensitivityPerEngineFamily_AndWritesItAsEvidence()
    {
        var report = await CrossEngineCheck.RunAsync(Ladder, nautilus: null, TimeProvider.System);

        report.Entries.Should().ContainSingle().Which.AgainstReference!.Agrees.Should().BeTrue();
        report.TimeInForceConventionSensitivity.Select(o => o.Family.Name).Should().Equal(
            "meridian-conservative", "meridian-optimistic", "nautilus-trader-1.231.0", "nautilus-trader-1.231.0-venue-day");
        report.TimeInForceConventionSensitivity.Should().OnlyContain(o => o.Reference.Status == EngineRunStatus.Completed);
        // The limit sensitivity holds stops and time in force at Meridian's native rules, so every row evaluates.
        report.LimitConventionSensitivity.Should().HaveCount(LimitFillConventions.All.Count)
            .And.OnlyContain(o => o.Reference.Status == EngineRunStatus.Completed);
        // LEAN has no immediate-or-cancel time in force, so it cannot evaluate this scenario at all.
        report.StopConventionSensitivity.Select(o => o.Family.Name).Should().NotContain("quantconnect-lean");

        var directory = Path.Combine(Path.GetTempPath(), $"meridian-tif-evidence-{Guid.NewGuid():N}");
        try
        {
            var written = await CrossEngineCheck.WriteEvidenceAsync(report, directory);
            var path = written.Should().ContainSingle(p => p.EndsWith("time-in-force-convention-sensitivity.json", StringComparison.Ordinal)).Which;
            var text = await File.ReadAllTextAsync(path);
            text.Should().Contain("meridian.time-in-force-convention-sensitivity/v1").And.Contain("\"timeInForce\": \"ioc\"")
                .And.Contain(TimeInForceConventions.DayNotExpiredByVenue);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Scenario_IsRegisteredForTheCli()
        => SyntheticEngineScenarios.ByName["time-in-force-ladder"]().ContentHash().Should().Be(Ladder.ContentHash());
}
