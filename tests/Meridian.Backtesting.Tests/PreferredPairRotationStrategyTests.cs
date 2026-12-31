using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.PreferredRotation;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Rule-level tests for <see cref="PreferredPairRotationStrategy"/> against a scripted context
/// that fills every order in full at the next day's close, so each test isolates one rule.
/// </summary>
public sealed class PreferredPairRotationStrategyTests
{
    private const string A = "PCG-PA";
    private const string B = "PCG-PB";
    private const int Warmup = 45;

    [Fact]
    public void QuietSpread_NeverRotates()
    {
        var run = Run(Days(80, i => Day(Noisy(i), 23m)));

        run.Actions().Should().NotContain(PairRotationAction.Enter);
        run.Strategy.Journal.Should().HaveCount(80);
        run.Strategy.Journal[0].Action.Should().Be(PairRotationAction.EstablishBase);
    }

    [Fact]
    public void LegBYieldSpike_RotatesIntoB()
    {
        var run = Run(Days(60, i => Day(25m, i == Warmup ? 20m : 23m + 1.1m * Wave(i))));

        var entry = run.Strategy.Journal.Single(row => row.Action == PairRotationAction.Enter);
        entry.Direction.Should().Be(PairRotationDirection.IntoB);
        entry.ZScore.Should().BeLessThan(-2.0);
        run.Context.Orders.Should().Contain(order => order.Symbol == A && order.Quantity < 0);
    }

    [Fact]
    public void RotationSize_IsCappedByThinnerLegLiquidity()
    {
        // Leg B trades 1,000 shares a day at ~$23: 10% x $23K x 3 days is about $6.9K.
        var run = Run(Days(60, i => Day(i == Warmup ? 21m : Noisy(i), 23m, volumeB: 1_000)));

        var entry = run.Strategy.Journal.Single(row => row.Action == PairRotationAction.Enter);
        entry.RotationNotional.Should().BeInRange(6_500m, 6_900m);
    }

    [Fact]
    public void Entry_BlockedWhileWindowIsWarmingUp()
    {
        var run = Run(Days(40, i => Day(i == 20 ? 21m : Noisy(i), 23m)));

        run.Actions().Should().NotContain(PairRotationAction.Enter);
        run.Strategy.Journal[20].Reason.Should().Be("window_warming_up");
    }

    [Fact]
    public void Entry_BlockedWhenDeviationIsBelowFloor()
    {
        var run = Run(Days(60, i => Day(i == Warmup ? 24.5m : 25m + 0.02m * Wave(i), 23m)));

        run.Actions().Should().NotContain(PairRotationAction.Enter);
        run.Strategy.Journal[Warmup].Reason.Should().Be("deviation_too_low");
    }

    [Fact]
    public void Entry_BlockedWhenDeviationIsAboveCeiling()
    {
        var run = Run(Days(60, i => Day(i == Warmup ? 12m : 25m + 6m * Wave(i), 23m)));

        run.Actions().Should().NotContain(PairRotationAction.Enter);
        run.Strategy.Journal[Warmup].Reason.Should().Be("deviation_too_high");
    }

    [Fact]
    public void MissingVolumeBlocksTheLookbackWithoutClaimingZero()
    {
        var run = Run(Days(60, i => Day(i == Warmup ? 21m : Noisy(i), 23m, volumeB: i == Warmup - 1 ? null : 5_000)));

        run.Strategy.Journal[Warmup].Reason.Should().Be("volume_unavailable");
        run.Strategy.Journal[Warmup].Action.Should().Be(PairRotationAction.None);
    }

    [Fact]
    public void Entry_BlockedOnZeroVolumeDay()
    {
        var run = Run(Days(60, i => Day(i == Warmup ? 21m : Noisy(i), 23m, volumeB: i == Warmup ? 0 : 5_000)));

        run.Strategy.Journal[Warmup].Reason.Should().Be("no_volume");
        run.Strategy.Journal[Warmup].Action.Should().Be(PairRotationAction.None);
    }

    [Fact]
    public void Exit_OnMaxHold_WhenSpreadShiftsAndStays()
    {
        // Both legs reprice together after the dislocation, so the rotation shows no loss and
        // the spread never reverts: only the clock can close it.
        var run = Run(Days(80, i => Day(i >= Warmup ? 21m : Noisy(i), 23m)));

        var entryIndex = run.IndexOf(PairRotationAction.Enter);
        var exitIndex = run.IndexOf(PairRotationAction.Exit);
        entryIndex.Should().Be(Warmup);
        run.Strategy.Journal[exitIndex].Reason.Should().Be("max_hold");
        (exitIndex - entryIndex).Should().Be(15);
    }

    [Fact]
    public void Exit_OnStopLoss_WhenBoughtLegKeepsFalling()
    {
        var run = Run(Days(60, i => Day(i < Warmup ? Noisy(i) : i == Warmup ? 21m : 21m - 0.4m * (i - Warmup), 23m)));

        var exit = run.Strategy.Journal.First(row => row.Action == PairRotationAction.Exit);
        exit.Reason.Should().Be("stop_loss");
        run.IndexOf(PairRotationAction.Exit).Should().BeLessThan(Warmup + 15);
    }

    [Fact]
    public void Exit_UnwindsOnlyWhatWasBought_AndRestoresTheSoldLeg()
    {
        var run = Run(Days(70, i => Day(i == Warmup ? 21m : Noisy(i), 23m)));

        run.Strategy.Journal.Should().Contain(row => row.Action == PairRotationAction.Exit && row.Reason == "z_reverted");
        run.Strategy.OpenRotation.Should().BeNull();
        run.Context.Positions[A].Quantity.Should().BeGreaterThan(0);
        run.Context.Positions[B].Quantity.Should().BeGreaterThan(0);
        // Legs are sized at the signal close and fill a day later, so cash can dip by the
        // overnight move on one leg; it must stay inside the 5% left uninvested, not compound.
        run.Context.Cash.Should().BeGreaterThan(-1_250m,
            "the unwind buys back only what cash allows, repaying the entry's fill-gap shortfall");
    }

    [Fact]
    public void NonTradingDays_DoNotAdvanceWindowsOrTheJournal()
    {
        var days = Days(60, i => Day(Noisy(i), 23m));
        var withWeekends = days.SelectMany(day => new[] { day, null, null }).ToList();

        var run = Run(withWeekends);

        run.Strategy.Journal.Should().HaveCount(60);
    }

    [Fact]
    public void DataGapBeyondCarryForwardLimit_ColdStartsTheWindow()
    {
        // Leg B prints nothing for six sessions; a dislocation ten sessions later must not trade.
        var run = Run(Days(70, i => i is >= 40 and < 46
            ? Day(Noisy(i), null)
            : Day(i == 56 ? 21m : Noisy(i), 23m)));

        run.Strategy.Journal.Should().Contain(row => row.Reason == "stale_price");
        run.Strategy.Journal[56].Reason.Should().Be("window_warming_up");
        run.Actions().Should().NotContain(PairRotationAction.Enter);
    }

    [Fact]
    public void Parameters_RejectInvalidCombinations()
    {
        var sameLegs = () => new PreferredPairRotationStrategy(new PreferredPairRotationParameters { SymbolB = "pcg-pa" });
        var exitAboveEntry = () => new PreferredPairRotationStrategy(new PreferredPairRotationParameters { ExitZ = 2.5 });

        sameLegs.Should().Throw<ArgumentException>();
        exitAboveEntry.Should().Throw<ArgumentOutOfRangeException>();
    }

    // ------------------------------------------------------------------ //
    //  Scenario plumbing                                                   //
    // ------------------------------------------------------------------ //

    private sealed record DayBars(decimal? PriceA, long VolumeA, decimal? PriceB, long? VolumeB);

    private sealed record RunResult(PreferredPairRotationStrategy Strategy, ScriptedBacktestContext Context)
    {
        public IEnumerable<PairRotationAction> Actions() => Strategy.Journal.Select(row => row.Action);

        public int IndexOf(PairRotationAction action) =>
            Strategy.Journal.ToList().FindIndex(row => row.Action == action);
    }

    private static decimal Wave(int i) => (decimal)Math.Sin(i * 1.3);

    /// <summary>Leg A price whose yield spread to a $23 leg B has a deviation of roughly 20bp.</summary>
    private static decimal Noisy(int i) => 25m + 1.2m * Wave(i);

    private static DayBars Day(decimal? priceA, decimal? priceB, long volumeA = 5_000, long? volumeB = 5_000) =>
        new(priceA, volumeA, priceB, volumeB);

    private static List<DayBars?> Days(int count, Func<int, DayBars> day) =>
        Enumerable.Range(0, count).Select(i => (DayBars?)day(i)).ToList();

    private static RunResult Run(IReadOnlyList<DayBars?> days)
    {
        var strategy = new PreferredPairRotationStrategy();
        var context = new ScriptedBacktestContext(25_000m, A, B);
        var date = new DateOnly(2016, 1, 4);
        strategy.Initialize(context);

        foreach (var day in days)
        {
            context.CurrentDate = date;
            if (day is not null)
            {
                // Orders placed at the previous day end fill against today's bars, before the
                // strategy sees them, mirroring the engine's next-bar timing.
                Deliver(strategy, context, A, day.PriceA, day.VolumeA, date);
                Deliver(strategy, context, B, day.PriceB, day.VolumeB, date);
            }

            strategy.OnDayEnd(date, context);
            date = date.AddDays(1);
        }

        return new RunResult(strategy, context);
    }

    private static void Deliver(
        PreferredPairRotationStrategy strategy, ScriptedBacktestContext context, string symbol, decimal? price, long? volume, DateOnly date)
    {
        if (price is null)
            return;

        var rounded = Math.Round(price.Value, 2);
        context.SetPrice(symbol, rounded);
        foreach (var fill in context.FillPending(symbol, rounded))
            strategy.OnOrderFill(fill, context);
        strategy.OnBar(new HistoricalBar(symbol, date, rounded, rounded, rounded, rounded, volume ?? 0L, "test")
        {
            VolumeStatus = volume.HasValue ? Meridian.Contracts.Domain.Models.VolumeAvailability.Available
                : Meridian.Contracts.Domain.Models.VolumeAvailability.Unavailable
        }, context);
    }
}
