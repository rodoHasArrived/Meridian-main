using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Services;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Tests.Strategies;
using Meridian.Ui.Shared.Serialization;
using Meridian.Ui.Shared.Services;
using Xunit;
using ExecutionSdk = Meridian.Execution.Sdk;

namespace Meridian.Tests.Ui;

/// <summary>
/// The parity report attributes the cash gap to the parent backtest over each booking's own
/// economics and sets it against tolerance bands beside the strict verdict. Figures are worked by
/// hand in the comments; positive is a cost to the observed run.
/// </summary>
public sealed class StrategyRunParityGapAttributionTests
{
    private const string Scope = "paper";
    private static readonly Guid Account = Guid.Parse("8c6b0029-9422-4961-ad61-a0ab6cbb242d");
    private static readonly DateTimeOffset At = new(2026, 5, 4, 14, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly From = new(2026, 5, 1);
    private static readonly DateOnly To = new(2026, 5, 31);
    private static string Root() => Path.Combine(Path.GetTempPath(), "Meridian.Tests", "parity-gap", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SameNetCashBookedDifferently_AttributesNoGapAndIsWithinTolerance()
    {
        // The backtest bought 10 at 100.10 and sold 10 at 101.90, its 0.10 of modelled slippage in
        // each price, with 1.00 commission a fill: -1,002 + 1,018 = 16.00.
        // Paper bought at 100.00 and sold at 102.00 inside the market and charged 1.00 of slippage
        // and 1.00 commission a fill as cash: -1,002 + 1,018 = 16.00. The same economics.
        var (store, paper) = await RunsAsync(
            [Fill("SPY", 10, 100.10m, 1m, At), Fill("SPY", -10, 101.90m, 1m, At.AddHours(1))],
            [Fill("SPY", 10, 100.00m, 1m, At), Fill("SPY", -10, 102.00m, 1m, At.AddHours(1))]);
        await using var journal = new ExecutionJournal(Root());
        await OrderAsync(journal, "o1", paper.RunId, ExecutionSdk.OrderSide.Buy, 10m, 100.00m, commission: 1m, fees: 0m, slippage: 1m, At);
        await OrderAsync(journal, "o2", paper.RunId, ExecutionSdk.OrderSide.Sell, 10m, 102.00m, commission: 1m, fees: 0m, slippage: 1m, At.AddHours(1));

        var report = (await new StrategyRunParityService(store).GetAsync(Account, paper.RunId, journal: journal, journalScope: Scope))!;

        report.Gap.Should().BeEquivalentTo(new
        {
            Status = StrategyRunGapAttributionStatus.Attributed,
            ObservedSource = TradeEconomicsSources.ExecutionJournal,
            BacktestNetCash = 16m,
            ObservedNetCash = 16m,
            TotalGap = 0m,
            ObservedExplicitSlippage = 2m,
            Matched = 2,
            Missed = 0,
            Extra = 0
        });
        report.Gap!.Components.Should().Be(new StrategyRunGapComponents(0m, 0m, null, 0m, 0m, 0m, 0m),
            "slippage in the backtest's price and slippage charged as paper cash are the same cost");
        report.Gap.Detail.Should().Contain("slippage is compared inside price");
        report.Gap.UnknownComponents.Should().BeEmpty();
        report.Banded!.Status.Should().Be(StrategyRunParityBandedStatus.WithinTolerance);
        // The price-only comparison sees paper as 2.00 better: the booking difference this attribution removes.
        report.Fills!.PriceEffect.Should().Be(-2m);
        report.Status.Should().Be("not-comparable", "the strict verdict is unchanged and still needs identical inputs");
    }

    [Fact]
    public async Task WithoutTheJournal_TheRunsOwnFillsAreReadAndTheMissingChargesAreNamed()
    {
        var (store, paper) = await RunsAsync(
            [Fill("SPY", 10, 100.10m, 1m, At), Fill("SPY", -10, 101.90m, 1m, At.AddHours(1))],
            [Fill("SPY", 10, 100.00m, 1m, At), Fill("SPY", -10, 102.00m, 1m, At.AddHours(1))]);

        var report = (await new StrategyRunParityService(store).GetAsync(Account, paper.RunId))!;

        report.Gap!.Status.Should().Be(StrategyRunGapAttributionStatus.Partial);
        report.Gap.ObservedSource.Should().Be(TradeEconomicsSources.RunFill);
        report.Gap.UnknownComponents.Should().Equal("observed fees", "observed slippage");
        // Without the paper slippage the run's fills come to 18.00, 2.00 more than the backtest.
        report.Gap.TotalGap.Should().Be(-2m);
        report.Banded!.Status.Should().Be(StrategyRunParityBandedStatus.Unassessed);
        report.Banded.Detail.Should().Contain("observed fees, observed slippage");
    }

    [Fact]
    public async Task AJournalThatDoesNotAccountForEveryFill_IsNotRead()
    {
        var (store, paper) = await RunsAsync([Fill("SPY", 10, 100m, 1m, At)], [Fill("SPY", 10, 100m, 1m, At)]);
        await using var journal = new ExecutionJournal(Root());
        await OrderAsync(journal, "o1", paper.RunId, ExecutionSdk.OrderSide.Buy, 6m, 100m, 1m, 0m, 0m, At);

        var report = (await new StrategyRunParityService(store).GetAsync(Account, paper.RunId, journal: journal, journalScope: Scope))!;

        report.Gap!.ObservedSource.Should().Be(TradeEconomicsSources.RunFill);
        report.Gap.Missed.Should().Be(0, "a scope or retention difference must not read as missed fills");
        report.Gap.Detail.Should().Contain("does not account for every fill this run retained");
    }

    [Fact]
    public void MissedExtraLateAndLargerFills_FallIntoTheirOwnBuckets()
    {
        // SPY pairs, 10 minutes late, bought 12 at 100.50 against the backtest's 10 at 100:
        // timing 10 x 0.50 = 5.00; charges 2.50 - 1.00 = 1.50; the 2 more bought cost 201.00.
        // QQQ: the backtest bought 5 at 200 for 1,001.00 with commission, which this run missed.
        // IWM: this run sold 3 at 50 for 150.00, which the backtest did not.
        var gap = StrategyRunGapAttribution.CompareEconomics(
            [Backtest("SPY", 10, 100m, 1m, At), Backtest("QQQ", 5, 200m, 1m, At)],
            [Paper("SPY", ExecutionSdk.OrderSide.Buy, 12m, 100.5m, 2m, 0.5m, 0m, At.AddMinutes(10)),
                Paper("IWM", ExecutionSdk.OrderSide.Sell, 3m, 50m, 0m, 0m, 0m, At)],
            From, To);

        gap.Components.Should().Be(new StrategyRunGapComponents(
            Price: 0m, Timing: 5m, Slippage: null, CommissionAndFees: 1.5m, Quantity: 201m, MissedFills: -1_001m, ExtraFills: -150m));
        // Backtest -1,001 - 1,001 = -2,002; observed -1,208.50 + 150 = -1,058.50.
        gap.TotalGap.Should().Be(-943.5m);
        (gap.Components!.Price + gap.Components.Timing + gap.Components.CommissionAndFees + gap.Components.Quantity
            + gap.Components.MissedFills + gap.Components.ExtraFills).Should().Be(gap.TotalGap!.Value);
        gap.Buckets!.Select(bucket => (bucket.Bucket, bucket.Orders, bucket.Gap)).Should().Equal(
            (StrategyRunGapBuckets.OnTime, 0, 0m),
            (StrategyRunGapBuckets.Delayed, 0, 0m),
            (StrategyRunGapBuckets.QuantityDifference, 1, 207.5m),
            (StrategyRunGapBuckets.Missed, 1, -1_001m),
            (StrategyRunGapBuckets.Extra, 1, -150m));
        // Each bucket carries its own split, and it adds up to the bucket's gap.
        gap.Buckets!.Single(bucket => bucket.Bucket == StrategyRunGapBuckets.QuantityDifference).Components.Should().Be(
            new StrategyRunGapComponents(Price: 0m, Timing: 5m, Slippage: null, CommissionAndFees: 1.5m, Quantity: 201m, MissedFills: 0m, ExtraFills: 0m));
        gap.Buckets!.Single(bucket => bucket.Bucket == StrategyRunGapBuckets.Missed).Components!.MissedFills.Should().Be(-1_001m);
        gap.PositionDifferences.Should().Equal("IWM", "QQQ", "SPY");
        gap.Symbols!.Select(row => (row.Symbol, row.Gap)).Should().Equal(("QQQ", -1_001m), ("SPY", 207.5m), ("IWM", -150m));
        gap.Delayed.Should().Be(1);

        var strict = StrategyRunParityBandedVerdict.Evaluate(gap, new StrategyRunParityToleranceOptions());
        strict.Status.Should().Be(StrategyRunParityBandedStatus.OutsideTolerance);
        strict.Detail.Should().Contain("2 orders filled in only one run").And.Contain("1 paired orders filled different quantities")
            .And.NotContain("is beyond", "unmarked holdings offset that cash, so the cash gap supports no claim");
        // Within the count bands, but the runs hold different positions: no tolerance claim is made.
        var lenient = StrategyRunParityBandedVerdict.Evaluate(gap, new StrategyRunParityToleranceOptions
        {
            AbsoluteGapTolerance = 1_000m,
            MaxUnmatchedFills = 2,
            MaxQuantityDifferences = 1
        });
        lenient.Status.Should().Be(StrategyRunParityBandedStatus.Unassessed);
        lenient.Detail.Should().Contain("different quantities of IWM, QQQ, SPY");
    }

    [Fact]
    public void OffsettingMissedAndExtraFillsThatLeaveDifferentHoldings_AreNotWithinTolerance()
    {
        // Paper missed a 1,000 buy of SPY and made a 1,000 buy of QQQ instead: the cash nets to 0,
        // but the runs hold different positions.
        var gap = StrategyRunGapAttribution.CompareEconomics(
            [Backtest("SPY", 10, 100m, 0m, At)],
            [Paper("QQQ", ExecutionSdk.OrderSide.Buy, 5m, 200m, 0m, 0m, 0m, At)],
            From, To);
        gap.TotalGap.Should().Be(0m);

        var verdict = StrategyRunParityBandedVerdict.Evaluate(gap,
            new StrategyRunParityToleranceOptions { AbsoluteGapTolerance = 5m, MaxUnmatchedFills = 2 });

        verdict.Status.Should().Be(StrategyRunParityBandedStatus.Unassessed);
        verdict.AllowedGap.Should().BeNull();
        gap.Detail.Should().Contain("holding different quantities of QQQ, SPY");
    }

    [Fact]
    public void AMissedRoundTrip_LeavesTheSameHoldings_SoItsRealizedCashIsSetAgainstTheBands()
    {
        // The backtest bought 10 SPY at 100 and sold them at 101; paper made neither trade. Both end
        // flat, so the 10.00 the backtest realized is a gap that needs no marks.
        var gap = StrategyRunGapAttribution.CompareEconomics(
            [Backtest("SPY", 10, 100m, 0m, At), Backtest("SPY", -10, 101m, 0m, At.AddHours(1)), Backtest("QQQ", 1, 50m, 0m, At)],
            [Paper("QQQ", ExecutionSdk.OrderSide.Buy, 1m, 50m, 0m, 0m, 0m, At)],
            From, To);

        gap.PositionDifferences.Should().BeEmpty();
        gap.TotalGap.Should().Be(10m);
        var options = new StrategyRunParityToleranceOptions { AbsoluteGapTolerance = 10m, MaxUnmatchedFills = 2 };
        StrategyRunParityBandedVerdict.Evaluate(gap, options).Status.Should().Be(StrategyRunParityBandedStatus.WithinTolerance);
        options.AbsoluteGapTolerance = 9.99m;
        StrategyRunParityBandedVerdict.Evaluate(gap, options).Detail.Should().Contain("10.00 is beyond the 9.99 allowed");
    }

    [Fact]
    public async Task AnObservedScaleTheBacktestNeverBooked_MakesTheGapPartial()
    {
        // The backtest books every fill at 1x (it refuses other lot multipliers); paper stamped ES at 50x.
        var (store, paper) = await RunsAsync([Fill("ES", 2, 5_000m, 0m, At)], [Fill("ES", 2, 5_000m, 0m, At) with
        {
            ObservedCosts = new(500_000m, CommissionReported: true)
        }]);
        await using var journal = new ExecutionJournal(Root());
        await OrderAsync(journal, "o1", paper.RunId, ExecutionSdk.OrderSide.Buy, 2m, 5_000m, 0m, 0m, 0m, At, symbol: "ES", bookedMultiplier: 50m);

        var report = (await new StrategyRunParityService(store).GetAsync(Account, paper.RunId, journal: journal, journalScope: Scope))!;

        report.Gap!.ObservedSource.Should().Be(TradeEconomicsSources.ExecutionJournal);
        report.Gap.BacktestNetCash.Should().Be(-10_000m, "the backtest's fill is valued at the 1x it booked, not paper's 50x");
        report.Gap.ObservedNetCash.Should().Be(-500_000m);
        report.Gap.Status.Should().Be(StrategyRunGapAttributionStatus.Partial);
        report.Gap.UnknownComponents.Should().Contain("backtest multiplier");
        report.Banded!.Status.Should().Be(StrategyRunParityBandedStatus.Unassessed);
    }

    [Fact]
    public async Task AFaceValueSymbolOnlyTheBacktestTraded_IsValuedAtPercentOfPar()
    {
        // 100,000 face at 101 is 101,000, not 10,100,000. With the backtest's lot conventions it is known.
        var bond = Fill("BOND1", 100_000, 101m, 0m, At);
        var (store, paper) = await RunsAsync([bond, Fill("SPY", 10, 100m, 0m, At)], [Fill("SPY", 10, 100m, 0m, At)],
            backtestFaceValue: ["BOND1"]);
        await using var journal = new ExecutionJournal(Root());
        await OrderAsync(journal, "o1", paper.RunId, ExecutionSdk.OrderSide.Buy, 10m, 100m, 0m, 0m, 0m, At);

        var report = (await new StrategyRunParityService(store).GetAsync(Account, paper.RunId, journal: journal, journalScope: Scope))!;

        report.Gap!.Components!.MissedFills.Should().Be(-101_000m);
        report.Gap.BacktestTradedValue.Should().Be(102_000m);
        report.Gap.UnknownComponents.Should().NotContain("backtest multiplier");

        // Without the conventions the backtest's scale for a symbol paper never traded is unknown.
        var (legacyStore, legacyPaper) = await RunsAsync([bond, Fill("SPY", 10, 100m, 0m, At)], [Fill("SPY", 10, 100m, 0m, At)]);
        var legacy = (await new StrategyRunParityService(legacyStore).GetAsync(Account, legacyPaper.RunId, journal: journal, journalScope: Scope))!;
        legacy.Gap!.UnknownComponents.Should().Contain("backtest multiplier");
        legacy.Banded!.Status.Should().Be(StrategyRunParityBandedStatus.Unassessed);
    }

    [Fact]
    public void VariationMarginFills_AreLeftOutOfTheComponentsAndTheTotalAlike()
    {
        // ES settles variation margin in paper; SPY pairs with a 1.00 price gap.
        var futures = TradeEconomics.FromJournalFill(new JournalRunFill("f1", "ES", ExecutionSdk.OrderSide.Buy, 1m, 5_000m,
            0m, 0m, 0m, At, ValueFactor: 50m, SettlesVariationMargin: true, Currency: "USD"));
        var gap = StrategyRunGapAttribution.CompareEconomics(
            [Backtest("ES", 1, 5_000m, 0m, At), Backtest("SPY", 1, 100m, 0m, At)],
            [futures, Paper("SPY", ExecutionSdk.OrderSide.Buy, 1m, 101m, 0m, 0m, 0m, At)],
            From, To);

        gap.ExcludedSymbols.Should().Equal("ES");
        gap.TotalGap.Should().Be(1m);
        gap.Components!.Price.Should().Be(1m);
        gap.Symbols!.Sum(row => row.Gap).Should().Be(gap.TotalGap!.Value);
        gap.Buckets!.Sum(bucket => bucket.Gap).Should().Be(gap.TotalGap!.Value);
        gap.Status.Should().Be(StrategyRunGapAttributionStatus.Partial);
        gap.UnknownComponents.Should().Contain("observed cash");
        gap.Detail.Should().Contain("Left out: ES");

        var onlyFutures = StrategyRunGapAttribution.CompareEconomics([Backtest("ES", 1, 5_000m, 0m, At)], [futures], From, To);
        onlyFutures.Status.Should().Be(StrategyRunGapAttributionStatus.Unassessed);
        onlyFutures.ExcludedSymbols.Should().Equal("ES");
    }

    [Fact]
    public void ObservedFillsInMoreThanOneCurrency_MakeTheGapPartial()
    {
        var gap = StrategyRunGapAttribution.CompareEconomics(
            [Backtest("SPY", 10, 100m, 0m, At), Backtest("SAP", 10, 100m, 0m, At)],
            [Paper("SPY", ExecutionSdk.OrderSide.Buy, 10m, 100m, 0m, 0m, 0m, At),
                Paper("SAP", ExecutionSdk.OrderSide.Buy, 10m, 100m, 0m, 0m, 0m, At, currency: null)],
            From, To);

        gap.Status.Should().Be(StrategyRunGapAttributionStatus.Partial);
        gap.UnknownComponents.Should().Equal("observed currency");
        StrategyRunParityBandedVerdict.Evaluate(gap, new StrategyRunParityToleranceOptions()).Status
            .Should().Be(StrategyRunParityBandedStatus.Unassessed);
    }

    [Fact]
    public async Task AJournalFillWhoseCurrencyTheJournalDoesNotVouchFor_MakesTheGapPartial()
    {
        var (store, paper) = await RunsAsync([Fill("SPY", 10, 100m, 0m, At)], [Fill("SPY", 10, 100m, 0m, At)]);
        await using var journal = new ExecutionJournal(Root());
        await OrderAsync(journal, "o1", paper.RunId, ExecutionSdk.OrderSide.Buy, 10m, 100m, 0m, 0m, 0m, At, usdEquity: false);

        var report = (await new StrategyRunParityService(store).GetAsync(Account, paper.RunId, journal: journal, journalScope: Scope))!;

        report.Gap!.ObservedSource.Should().Be(TradeEconomicsSources.ExecutionJournal);
        report.Gap.TotalGap.Should().Be(0m);
        report.Gap.UnknownComponents.Should().Equal("observed currency");
        report.Banded!.Status.Should().Be(StrategyRunParityBandedStatus.Unassessed);
    }

    [Fact]
    public async Task JournalRunFills_FollowThePaperBooksReplayRuleForUnstampedRecords()
    {
        await using var journal = new ExecutionJournal(Root());
        await OrderAsync(journal, "stamped", "run-1", ExecutionSdk.OrderSide.Buy, 1m, 2.5m, 0m, 0m, 0m, At, symbol: "OPT1", bookedMultiplier: 100m);
        await OrderAsync(journal, "legacy", "run-1", ExecutionSdk.OrderSide.Buy, 1m, 2.5m, 0m, 0m, 0m, At.AddMinutes(1), symbol: "OPT2",
            usdEquity: false, lotMultiplier: 100m);
        await OrderAsync(journal, "plain", "run-1", ExecutionSdk.OrderSide.Buy, 10m, 100m, 0m, 0m, 0m, At.AddMinutes(2));

        var fills = (await journal.RunFillsAsync(Account, "run-1", scope: Scope)).Fills;

        fills.Select(fill => (fill.OrderId, fill.ValueFactor, fill.MultiplierKnown, fill.Currency)).Should().Equal(
            ("stamped", 100m, true, "USD"),
            // An unstamped record was booked at 1x by a paper book; with a lot multiplier of 100 another book may not have.
            ("legacy", 1m, false, (string?)null),
            ("plain", 1m, true, "USD"));
        TradeEconomics.FromJournalFill(fills[1]).UnknownComponents.Should().Equal("multiplier");
    }

    [Fact]
    public async Task AnUnreadableJournal_IsNamedInTheGapAndTheChecks()
    {
        var (store, paper) = await RunsAsync([Fill("SPY", 10, 100m, 1m, At)], [Fill("SPY", 10, 100m, 1m, At)]);
        // A disposed journal throws on every read, as an unreadable one does.
        var journal = new ExecutionJournal(Root());
        await journal.DisposeAsync();

        var report = (await new StrategyRunParityService(store).GetAsync(Account, paper.RunId, journal: journal, journalScope: Scope))!;

        report.Gap!.ObservedSource.Should().Be(TradeEconomicsSources.RunFill);
        report.Gap.Detail.Should().Contain("execution journal could not be read");
        report.Checks.Should().ContainSingle(check => check.Code == "GAP_ATTRIBUTION" && check.Status == "unassessed");
    }

    [Fact]
    public void TimingTolerance_DecidesWhetherAPriceDifferenceIsPriceOrTiming()
    {
        // 10 at 101 against 100, 30 seconds apart: 10.00 either way.
        TradeEconomics[] backtest = [Backtest("SPY", 10, 100m, 0m, At)];
        TradeEconomics[] observed = [Paper("SPY", ExecutionSdk.OrderSide.Buy, 10m, 101m, 0m, 0m, 0m, At.AddSeconds(30))];

        var onTime = StrategyRunGapAttribution.CompareEconomics(backtest, observed, From, To);
        var late = StrategyRunGapAttribution.CompareEconomics(backtest, observed, From, To,
            new StrategyRunParityToleranceOptions { TimingToleranceSeconds = 10 });

        onTime.Components!.Price.Should().Be(10m);
        onTime.Components.Timing.Should().Be(0m);
        late.Components!.Price.Should().Be(0m);
        late.Components.Timing.Should().Be(10m);
        late.Buckets!.Single(bucket => bucket.Bucket == StrategyRunGapBuckets.Delayed).Gap.Should().Be(10m);
    }

    [Fact]
    public void RelativeTolerance_ScalesWithTheBacktestsTradedValue()
    {
        TradeEconomics[] backtest = [Backtest("SPY", 10, 100m, 0m, At)];
        TradeEconomics[] observed = [Paper("SPY", ExecutionSdk.OrderSide.Buy, 10m, 100.04m, 0m, 0m, 0m, At)];
        var gap = StrategyRunGapAttribution.CompareEconomics(backtest, observed, From, To);

        // 0.40 on 1,000 traded is 4 bp: inside 5 bp (0.50), outside 3 bp (0.30).
        StrategyRunParityBandedVerdict.Evaluate(gap, new StrategyRunParityToleranceOptions { RelativeGapToleranceBasisPoints = 5m })
            .Status.Should().Be(StrategyRunParityBandedStatus.WithinTolerance);
        StrategyRunParityBandedVerdict.Evaluate(gap, new StrategyRunParityToleranceOptions { RelativeGapToleranceBasisPoints = 3m })
            .Should().BeEquivalentTo(new { Status = StrategyRunParityBandedStatus.OutsideTolerance, AllowedGap = 0.3m, TotalGap = 0.4m });
    }

    [Fact]
    public void WhenBothSidesRetainThePriceBeforeSlippage_SlippageIsSplitFromPrice()
    {
        // Both paper-style: 10 at 100 with 1.00 slippage cash against 10 at 100.20 with 3.00.
        // Price 10 x 0.20 = 2.00; slippage 3.00 - 1.00 = 2.00.
        var gap = StrategyRunGapAttribution.CompareEconomics(
            [Paper("SPY", ExecutionSdk.OrderSide.Buy, 10m, 100m, 0m, 0m, 1m, At)],
            [Paper("SPY", ExecutionSdk.OrderSide.Buy, 10m, 100.2m, 0m, 0m, 3m, At)],
            From, To);

        gap.Components!.Price.Should().Be(2m);
        gap.Components.Slippage.Should().Be(2m);
        gap.TotalGap.Should().Be(4m);
        gap.Detail.Should().NotContain("compared inside price");
    }

    [Fact]
    public void NoFillsOnTheSharedDates_IsUnassessed()
    {
        var gap = StrategyRunGapAttribution.CompareEconomics([Backtest("SPY", 10, 100m, 0m, At.AddYears(-1))], [], From, To);

        gap.Status.Should().Be(StrategyRunGapAttributionStatus.Unassessed);
        StrategyRunParityBandedVerdict.Evaluate(gap, new StrategyRunParityToleranceOptions()).Status
            .Should().Be(StrategyRunParityBandedStatus.Unassessed);
        StrategyRunParityBandedVerdict.Evaluate(null, new StrategyRunParityToleranceOptions()).Status
            .Should().Be(StrategyRunParityBandedStatus.Unassessed);
    }

    [Theory]
    [InlineData(-0.01, 0, 60, 0, 0, "AbsoluteGapTolerance")]
    [InlineData(0, -1, 60, 0, 0, "RelativeGapToleranceBasisPoints")]
    [InlineData(0, 10_001, 60, 0, 0, "RelativeGapToleranceBasisPoints")]
    [InlineData(0, 0, -1, 0, 0, "TimingToleranceSeconds")]
    [InlineData(0, 0, 86_401, 0, 0, "TimingToleranceSeconds")]
    [InlineData(0, 0, 60, -1, 0, "MaxUnmatchedFills")]
    [InlineData(0, 0, 60, 0, -1, "MaxQuantityDifferences")]
    public void InvalidToleranceOptions_AreRefused(double absolute, double relative, int timing, int unmatched, int quantity, string field)
    {
        var options = new StrategyRunParityToleranceOptions
        {
            AbsoluteGapTolerance = (decimal)absolute,
            RelativeGapToleranceBasisPoints = (decimal)relative,
            TimingToleranceSeconds = timing,
            MaxUnmatchedFills = unmatched,
            MaxQuantityDifferences = quantity
        };

        options.Validate().Should().Contain($"{StrategyRunParityToleranceOptions.SectionKey}:{field}");
        FluentActions.Invoking(() => new StrategyRunParityService(new StrategyRunStore(), options)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void DefaultToleranceOptions_AreValid() =>
        new StrategyRunParityToleranceOptions().Validate().Should().BeNull();

    [Fact]
    public async Task TheReportSerializesTheGapAndBandedVerdictBesideTheExistingFields()
    {
        var (store, paper) = await RunsAsync([Fill("SPY", 10, 100m, 1m, At)], [Fill("SPY", 10, 100m, 1m, At)]);
        var report = (await new StrategyRunParityService(store).GetAsync(Account, paper.RunId))!;

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(report, ExecutionWorkflowJsonContext.Default.StrategyRunParityReport));

        json.RootElement.GetProperty("status").GetString().Should().Be(report.Status);
        json.RootElement.GetProperty("gap").GetProperty("components").GetProperty("commissionAndFees").GetDecimal().Should().Be(0m);
        json.RootElement.GetProperty("gap").GetProperty("buckets").GetArrayLength().Should().Be(5);
        json.RootElement.GetProperty("banded").GetProperty("bands").GetProperty("timingToleranceSeconds").GetInt32().Should().Be(60);
    }

    [Fact]
    public async Task DifferentStrategyVersion_AttributesNothing()
    {
        var (store, paper) = await RunsAsync([Fill("SPY", 10, 100m, 1m, At)], [Fill("SPY", 10, 100m, 1m, At)], paperVersion: "v2");

        var report = (await new StrategyRunParityService(store).GetAsync(Account, paper.RunId))!;

        report.Gap.Should().BeNull();
        report.Banded!.Status.Should().Be(StrategyRunParityBandedStatus.Unassessed);
    }

    private static FillEvent Fill(string symbol, long quantity, decimal price, decimal commission, DateTimeOffset at) =>
        new(Guid.NewGuid(), Guid.NewGuid(), symbol, quantity, price, commission, at)
        {
            ObservedCosts = new(Math.Abs(quantity) * price, CommissionReported: true)
        };

    private static TradeEconomics Backtest(string symbol, long quantity, decimal price, decimal commission, DateTimeOffset at) =>
        TradeEconomics.FromBacktestFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), symbol, quantity, price, commission, at));

    private static TradeEconomics Paper(string symbol, ExecutionSdk.OrderSide side, decimal quantity, decimal price,
        decimal commission, decimal fees, decimal slippage, DateTimeOffset at, string? currency = "USD") =>
        TradeEconomics.FromJournalFill(new JournalRunFill(Guid.NewGuid().ToString("N"), symbol, side, quantity, price,
            commission, fees, slippage, at, Currency: currency));

    private static async Task<(StrategyRunStore Store, StrategyRunEntry Paper)> RunsAsync(
        IReadOnlyList<FillEvent> backtestFills, IReadOnlyList<FillEvent> paperFills, string paperVersion = "v1",
        IReadOnlyList<string>? backtestFaceValue = null)
    {
        var backtest = Run(RunType.Backtest, "v1", backtestFills);
        if (backtestFaceValue is not null)
            backtest = backtest with
            {
                Metrics = backtest.Metrics! with
                {
                    EngineMetadata = new BacktestEngineMetadata("native")
                    {
                        InputCoverage = new BacktestInputCoverage(1m, [], [])
                        {
                            SecurityInputs = [.. backtestFills.Select(fill => fill.Symbol).Distinct().Select(symbol => new ReplaySecurityInput(
                                symbol, At.AddDays(-30), At.AddDays(30), At, ReplayIdentityLookup.Unavailable, null, null, null, null, null,
                                backtestFaceValue.Contains(symbol) ? SecurityLotUnitKind.FaceValue : SecurityLotUnitKind.Shares, 1m,
                                ReplayTickLookup.Unavailable, []))]
                        }
                    }
                }
            };
        var paper = Run(RunType.Paper, paperVersion, paperFills) with { ParentRunId = backtest.RunId };
        var store = new StrategyRunStore();
        await store.RecordRunAsync(backtest);
        await store.RecordRunAsync(paper);
        return (store, paper);
    }

    private static StrategyRunEntry Run(RunType type, string version, IReadOnlyList<FillEvent> fills) =>
        StrategyRunEntry.Start("trend", "Trend", type) with
        {
            FundAccountId = Account,
            ParameterSet = new Dictionary<string, string> { ["strategyVersion"] = version },
            StartedAt = At.AddDays(-1),
            EndedAt = At.AddDays(5),
            Metrics = new BacktestResult(new BacktestRequest(From, To), new HashSet<string> { "SPY" }, [], [], fills,
                PromotionTestMetrics.Create(), new global::Meridian.Ledger.Ledger(), TimeSpan.Zero, 1)
        };

    private static async Task OrderAsync(ExecutionJournal journal, string id, string runId, ExecutionSdk.OrderSide side,
        decimal quantity, decimal fill, decimal commission, decimal fees, decimal slippage, DateTimeOffset at,
        string symbol = "SPY", decimal? bookedMultiplier = null, bool usdEquity = true, decimal? lotMultiplier = null)
    {
        await journal.AppendAsync(new(1, $"dispatch:{id}", Scope, Account, id, "Dispatch", at.AddSeconds(-1),
            Request: new()
            {
                ClientOrderId = id,
                FundAccountId = Account,
                Symbol = symbol,
                Side = side,
                Type = ExecutionSdk.OrderType.Market,
                Quantity = quantity,
                StrategyId = "trend",
                Metadata = new Dictionary<string, string> { ["runId"] = runId }
            },
            ReportingAssetClass: usdEquity ? "USD_US_EQUITY" : null));
        await journal.AppendAsync(new(1, $"fill:{id}", Scope, Account, id, "Fill", at, Report: new()
        {
            OrderId = id,
            Symbol = symbol,
            Side = side,
            FilledQuantity = quantity,
            FillPrice = fill,
            Commission = commission,
            Fees = fees,
            SlippageCost = slippage,
            OrderStatus = ExecutionSdk.OrderStatus.Filled,
            ReportType = ExecutionSdk.ExecutionReportType.Fill,
            Timestamp = at,
            BookedMoneyMultiplier = bookedMultiplier,
            LotMultiplier = lotMultiplier ?? bookedMultiplier
        }));
    }
}
