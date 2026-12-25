using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Re-running a backtest with one disputed day at a time read from the other source. The oracle
/// for a replaced day is a separate store that physically holds the base source's bars with that
/// day taken from the other source. Unless a test says otherwise, every bar has one price, costs
/// are zero, and the rule buys the day after a close below 95 and sells three days later.
/// </summary>
public sealed class StrategyBuilderDecisiveDaysTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"meridian-builder-days-{Guid.NewGuid():N}")).FullName;
    private List<DateOnly> _sessions = Weekdays(new DateOnly(2021, 3, 1), 45);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("ALPHA", "BETA")]
    [InlineData("BETA", "ALPHA")]
    public async Task EachDay_MatchesAStoreThatHoldsThatDayFromTheOtherSource(string from, string to)
    {
        var both = await BothAsync("both", LosingDip);

        var result = await Research(both).DecisiveDaysAsync(new(Request(BuyTheDip()), from.ToLowerInvariant(), to));

        result.Error.Should().BeNull();
        result.Should().BeEquivalentTo(new { BaseSource = from, OtherSource = to, DisputedDays = 2, SharedDays = 45, OneSidedDays = 0 });
        result.Days!.Select(day => day.Date).Should().BeEquivalentTo([_sessions[10], _sessions[20]]);
        result.Days!.Select(day => Math.Abs(day.Effect!.Value)).Should().BeInDescendingOrder();
        foreach (var day in result.Days!)
        {
            var expected = await OracleAsync(from, to, [day.Date], LosingDip);
            day.NetPnl.Should().Be(expected.Summary!.NetPnl);
            day.Effect.Should().Be(expected.Summary.NetPnl - result.BaseNetPnl).And.NotBe(0m);
            day.Agreement.Should().Be(StrategyBuilderProviderAgreement.DifferentTrades);
            day.Prices.Should().ContainSingle().Which.DifferenceBasisPoints.Should().Be(210.53m);
        }

        // Every difference between the two sources is on a disputed day.
        result.AllDaysEffect.Should().Be(result.TotalDifference).And.NotBe(0m);
        result.OutsideDisputedDays.Should().Be(0m);
        Reconciles(result);
        result.TotalDifference.Should().Be(result.OtherNetPnl - result.BaseNetPnl);
        Math.Sign(result.TotalDifference!.Value).Should().Be(from == "ALPHA" ? 1 : -1, "BETA gains where ALPHA loses");
    }

    [Fact]
    public async Task ReplacedDay_ReproducesTheOraclesFillsAndEquity()
    {
        var both = await BothAsync("both", LosingDip);
        var request = Request(BuyTheDip()) with { BarSources = ["ALPHA"], IncludeDailySeries = true };
        var view = StrategyBuilderBacktestService.ShareStoredBars(request)
            .Substituting(new BarSourceSubstitution("BETA", new HashSet<(string, DateOnly)> { ("DIP", _sessions[20]) }));

        var replaced = await Service(both).RunAsync(request, view, CancellationToken.None);
        var expected = await OracleAsync("ALPHA", "BETA", [_sessions[20]], LosingDip);

        replaced.Fills.Should().Equal(expected.Fills).And.HaveCount(4, "both dips are bought and sold");
        replaced.Equity.Should().Equal(expected.Equity);
    }

    [Fact]
    public async Task DifferenceOnAnUndisputedDaysOpen_IsReportedOutsideTheDisputedDays()
    {
        // BETA's run buys at session 21's open. Both closes agree that day, so it is never tested.
        static (decimal Open, decimal Close) Bar(string source, int session) =>
            (source == "BETA" && session == 21 ? 97m : LosingDip(source, session).Close, LosingDip(source, session).Close);
        var both = await BothAsync("both", Bar);

        var result = await Research(both).DecisiveDaysAsync(new(Request(BuyTheDip()), "ALPHA", "BETA"));

        result.Days!.Select(day => day.Date).Should().BeEquivalentTo([_sessions[10], _sessions[20]]);
        var allDays = await OracleAsync("ALPHA", "BETA", [_sessions[10], _sessions[20]], Bar);
        result.AllDaysEffect.Should().Be(allDays.Summary!.NetPnl - result.BaseNetPnl);
        result.OutsideDisputedDays.Should().Be(result.OtherNetPnl - allDays.Summary.NetPnl).And.NotBe(0m);
        Reconciles(result);
    }

    [Fact]
    public async Task DaysThatMatterOnlyTogether_AreNotCreditedToAnySingleDay()
    {
        // The two-day mean is below 95 only when both sessions 10 and 11 close at 94.
        static (decimal, decimal) Bar(string source, int session)
        {
            var price = session is 10 or 11 ? source == "BETA" ? 94m : 100m : session == 12 ? 96m : 100m;
            return (price, price);
        }
        var both = await BothAsync("both", Bar);
        var definition = BuyTheDip("average < 95") with { Series = [new() { Name = "average", Expression = "mean(X.close, 2, 2)" }] };

        var result = await Research(both).DecisiveDaysAsync(new(Request(definition), "ALPHA", "BETA"));

        result.Days.Should().HaveCount(2).And.OnlyContain(day =>
            day.Agreement == StrategyBuilderProviderAgreement.Identical && day.Effect == 0m);
        result.AllDaysAgreement.Should().Be(StrategyBuilderProviderAgreement.DifferentTrades);
        result.AllDaysEffect.Should().BePositive("both days together buy at 96 and sell at 100");
        result.ActingTogether.Should().Be(result.AllDaysEffect);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MoreThanThirtyDisputedDays_AreRefusedWithoutADayRun_AndTheSuggestedToleranceWorks(bool tied)
    {
        // Sessions 1 to 31 differ, by a different amount each or, when tied, by the same.
        (decimal, decimal) Bar(string source, int session)
        {
            var price = 100m + (source == "BETA" && session is >= 1 and <= 31 ? tied ? 1m : 0.2m + session * 0.01m : 0m);
            return (price, price);
        }
        var both = await BothAsync("both", Bar);
        var engines = 0;
        var research = Research(both, () => Interlocked.Increment(ref engines));
        var request = Request(BuyTheDip());

        var refused = await research.DecisiveDaysAsync(new(request, "ALPHA", "BETA"));

        refused.Days.Should().BeNull();
        refused.DisputedDays.Should().Be(31);
        refused.Error.Should().Contain("31 days are disputed at 10 bp").And.Contain("At most 30").And.Contain("adjust prices differently");
        engines.Should().Be(4, "only the two sources ran, each with its rules-off baseline");

        var tolerance = refused.ToleranceForLimit!.Value;
        refused.Error.Should().Contain(tolerance.ToString("0.##", CultureInfo.InvariantCulture) + " bp, 30 or fewer remain");
        var accepted = await research.DecisiveDaysAsync(new(request, "ALPHA", "BETA", tolerance));
        accepted.Error.Should().BeNull();
        accepted.DisputedDays.Should().Be(tied ? 0 : 30);
        accepted.Warnings!.Any(warning => warning.StartsWith("More than half of the days both sources have are disputed (30 of 45)"))
            .Should().Be(!tied);
    }

    [Fact]
    public async Task NoToleranceIsSuggested_WhenNoneAllowedWouldLeaveFewEnough()
    {
        // 1 against 100 is 99 / 50.5 of their average, above the largest tolerance allowed.
        var both = await BothAsync("both", (source, session) => source == "BETA" && session <= 30 ? (1m, 1m) : (100m, 100m));

        var refused = await Research(both).DecisiveDaysAsync(new(Request(BuyTheDip()), "ALPHA", "BETA"));

        refused.ToleranceForLimit.Should().BeNull();
        refused.Error.Should().Contain("No allowed tolerance leaves few enough");
    }

    [Fact]
    public async Task InstrumentTheOtherSourceLacksThatDay_KeepsItsBaseBar()
    {
        var both = await BothAsync("both", LosingDip);
        await StoreAsync(both, "HOLD", "ALPHA", Rising);
        await StoreAsync(both, "HOLD", "BETA", Rising, keep: session => session != 10);
        var definition = BuyTheDip() with
        {
            Instruments = [new() { Alias = "X", Symbol = "DIP" }, new() { Alias = "H", Symbol = "HOLD" }],
            BaseAllocations = [new() { Instrument = "H", Weight = 0.2m }]
        };

        var result = await Research(both).DecisiveDaysAsync(new(Request(definition), "ALPHA", "BETA"));

        result.Error.Should().BeNull();
        result.OneSidedDays.Should().Be(1);
        result.Warnings.Should().Contain("1 days have a price from only one source. They are not tested.");
        var day = result.Days!.Single(row => row.Date == _sessions[10]);
        day.Error.Should().BeNull();
        day.Prices.Should().ContainSingle().Which.Symbol.Should().Be("DIP");

        var oracle = await OracleRootAsync("ALPHA", "BETA", [_sessions[10]], LosingDip);
        await StoreAsync(oracle, "HOLD", "ALPHA", Rising);
        day.NetPnl.Should().Be((await Service(oracle).RunAsync(Request(definition))).Summary!.NetPnl);
    }

    [Fact]
    public async Task NoDisputedDay_SucceedsAndLeavesTheWholeDifferenceOutside()
    {
        // Within the tolerance at the closes; only the fill day's open differs.
        var both = await BothAsync("both", (source, session) =>
            (source == "BETA" && session == 11 ? 90m : LosingDip("ALPHA", session).Close, LosingDip("ALPHA", session).Close));

        var result = await Research(both).DecisiveDaysAsync(new(Request(BuyTheDip()), "ALPHA", "BETA"));

        result.Error.Should().BeNull();
        result.Days.Should().BeEmpty();
        result.Should().BeEquivalentTo(new { DisputedDays = 0, SumOfDayEffects = 0m, ActingTogether = 0m, AllDaysEffect = 0m });
        result.OutsideDisputedDays.Should().Be(result.TotalDifference).And.NotBe(0m);
        result.AllDaysAgreement.Should().BeNull("no run replaced anything");
    }

    [Fact]
    public async Task AFailedDay_IsUnknownAndLastNotZero()
    {
        var both = await BothAsync("both", LosingDip);
        var engines = 0;
        // Each run opens an engine for the rules and one for the baseline: ALPHA, BETA, all days, then the days.
        var result = await Research(both, () => FailOn(7, ref engines)).DecisiveDaysAsync(new(Request(BuyTheDip()), "ALPHA", "BETA"));

        result.Days.Should().HaveCount(2);
        result.Days![0].Effect.Should().NotBeNull();
        result.Days[1].Should().BeEquivalentTo(new { NetPnl = (decimal?)null, Effect = (decimal?)null, Agreement = (StrategyBuilderProviderAgreement?)null });
        result.Days[1].Error.Should().Contain("synthetic failure");
        result.SumOfDayEffects.Should().Be(result.Days[0].Effect);
        result.Warnings.Should().Contain(warning => warning.StartsWith("1 of 2 single-day runs failed"));
        Reconciles(result);
    }

    [Fact]
    public async Task FailedAllDaysRun_LeavesTheSplitUnknown()
    {
        var both = await BothAsync("both", LosingDip);
        var engines = 0;

        var result = await Research(both, () => FailOn(5, ref engines)).DecisiveDaysAsync(new(Request(BuyTheDip()), "ALPHA", "BETA"));

        result.Days.Should().HaveCount(2).And.OnlyContain(day => day.Effect != null);
        result.TotalDifference.Should().NotBeNull();
        new[] { result.AllDaysEffect, result.ActingTogether, result.OutsideDisputedDays }.Should().OnlyContain(value => value == null);
    }

    [Fact]
    public async Task OnlyDisputedDay_FailingLeavesEveryPartUnknown()
    {
        var both = await BothAsync("both", (source, session) => session == 20 ? (100m, 100m) : LosingDip(source, session));
        var engines = 0;

        var result = await Research(both, () => FailOn(5, ref engines)).DecisiveDaysAsync(new(Request(BuyTheDip()), "ALPHA", "BETA"));

        engines.Should().Be(5, "one disputed day needs one replaced run, not two");
        result.Days.Should().ContainSingle().Which.Effect.Should().BeNull();
        new[] { result.SumOfDayEffects, result.AllDaysEffect, result.ActingTogether, result.OutsideDisputedDays }.Should().OnlyContain(value => value == null);
    }

    [Fact]
    public async Task UnusableRequests_AreRefusedWithTheReason()
    {
        var both = await BothAsync("both", LosingDip);
        var request = Request(BuyTheDip());
        async Task<string?> ErrorAsync(string? from, string? to, decimal tolerance = 10m)
        {
            var response = await Research(both).DecisiveDaysAsync(new(request, from, to, tolerance));
            response.Days.Should().BeNull();
            return response.Error;
        }

        (await ErrorAsync("ALPHA", " ")).Should().Contain("Name the source");
        (await ErrorAsync("ALPHA", " alpha")).Should().Contain("two different sources");
        (await ErrorAsync("ALPHA", "BETA", 10_001m)).Should().Contain("tolerance");
        (await ErrorAsync("ALPHA", "GAMMA")).Should().Contain("No daily bars from GAMMA are stored for DIP").And.Contain("not substituted");

        await StoreAsync(both, "DIP", "BETA", (_, _) => (99m, 99m), keep: session => session == 5, file: "again");
        (await ErrorAsync("ALPHA", "BETA")).Should().StartWith("BETA holds more than one bar");
    }

    [Fact]
    public async Task WarmupDays_AreNamedAsUntested()
    {
        // The only price difference is before the start date, so no day of the run is disputed.
        var both = await BothAsync("both", (source, session) => source == "BETA" && session == 2 ? (90m, 90m) : (100m, 100m));
        var request = Request(BuyTheDip()) with { From = _sessions[5], WarmupFrom = _sessions[0] };

        var result = await Research(both).DecisiveDaysAsync(new(request, "ALPHA", "BETA"));

        result.Error.Should().BeNull();
        result.DisputedDays.Should().Be(0);
        result.Warnings.Should().Contain(warning => warning.StartsWith("Warm-up days before the start date are not tested"));
    }

    [Fact]
    public async Task SealedWorkingSet_KeepsItsIdentity_AndAlteredDataIsRefused()
    {
        var both = await BothAsync("both", LosingDip);
        var manifest = await new FileResearchWorkingSetStore(new StorageOptions { RootPath = both })
            .SealAsync(new ResearchWorkingSetRequest("Two sources", ["DIP"], _sessions[0], _sessions[^1]), "researcher");
        var request = Request(BuyTheDip()) with { WorkingSetId = manifest.WorkingSetId };

        var result = await Research(both).DecisiveDaysAsync(new(request, "ALPHA", "BETA"));
        result.Error.Should().BeNull();
        result.DatasetIdentity.Should().Be(manifest.DatasetIdentity);
        result.Days.Should().HaveCount(2).And.OnlyContain(day => day.Error == null);

        // Changed while the study runs: the days already tested cannot stand beside the rest.
        var engines = 0;
        var midway = await Research(both, () =>
        {
            if (Interlocked.Increment(ref engines) == 7)
                StoreAsync(both, "DIP", "BETA", (_, _) => (99m, 99m)).GetAwaiter().GetResult();
        }).DecisiveDaysAsync(new(request, "ALPHA", "BETA"));
        midway.Days.Should().BeNull();
        midway.Error.Should().Contain("same sealed dataset").And.Contain("differ from their sealed size or hash");

        (await Research(both).DecisiveDaysAsync(new(request, "ALPHA", "BETA"))).Error.Should().Contain("working set check failed");
    }

    [Fact]
    public async Task AdjustedPrices_TestEveryDay_EvenWhereTheSourcesGiveDifferentDividendFactors()
    {
        // The sources differ by 1 bp on the day before the ex-date. That is within the tolerance, but
        // it gives each source its own dividend factor for every earlier price.
        var exDate = _sessions[26];
        static (decimal, decimal) Bar(string source, int session) =>
            session == 25 && source == "BETA" ? (100.01m, 100.01m) : LosingDip(source, session);
        var both = await BothAsync("both", Bar);
        var request = Request(BuyTheDip()) with { CorporateActions = StrategyBuilderCorporateActionSource.AdjustedPrices };

        var result = await Research(both, exDate: exDate).DecisiveDaysAsync(new(request, "ALPHA", "BETA"));

        result.Error.Should().BeNull();
        result.Days!.Select(day => day.Date).Should().BeEquivalentTo([_sessions[10], _sessions[20]]);
        foreach (var day in result.Days!)
        {
            day.Error.Should().BeNull();
            var oracle = await OracleRootAsync("ALPHA", "BETA", [day.Date], Bar);
            day.NetPnl.Should().Be((await Service(oracle, exDate: exDate).RunAsync(request)).Summary!.NetPnl);
        }
        result.AllDaysEffect.Should().NotBeNull();
        result.OutsideDisputedDays.Should().NotBeNull();
        Reconciles(result);
        result.Warnings.Should().Contain(warning => warning.Contains("day before an ex-date also changes every earlier price"));
    }

    [Fact]
    public async Task AdjustedPrices_ReplacingTheDayBeforeAnExDate_MatchesTheOracleItRescales()
    {
        // Session 20 is disputed and sets the dividend factor, so replacing it moves every earlier price.
        var exDate = _sessions[21];
        var both = await BothAsync("both", LosingDip);
        var request = Request(BuyTheDip()) with { CorporateActions = StrategyBuilderCorporateActionSource.AdjustedPrices };

        var result = await Research(both, exDate: exDate).DecisiveDaysAsync(new(request, "ALPHA", "BETA"));

        result.Days.Should().HaveCount(2).And.OnlyContain(row => row.Error == null);
        var day = result.Days!.Single(row => row.Date == _sessions[20]);
        var oracle = await OracleRootAsync("ALPHA", "BETA", [_sessions[20]], LosingDip);
        day.NetPnl.Should().Be((await Service(oracle, exDate: exDate).RunAsync(request)).Summary!.NetPnl);
        Reconciles(result);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(7)]
    public async Task SealedWorkingSet_AFailedRunIsNotReportedAsChangedData(int failing)
    {
        // Engine 5 is the run with every day replaced, engine 7 the first single day.
        var both = await BothAsync("both", LosingDip);
        var manifest = await new FileResearchWorkingSetStore(new StorageOptions { RootPath = both })
            .SealAsync(new ResearchWorkingSetRequest("Two sources", ["DIP"], _sessions[0], _sessions[^1]), "researcher");
        var engines = 0;

        var result = await Research(both, () => FailOn(failing, ref engines))
            .DecisiveDaysAsync(new(Request(BuyTheDip()) with { WorkingSetId = manifest.WorkingSetId }, "ALPHA", "BETA"));

        result.Error.Should().BeNull();
        result.DatasetIdentity.Should().Be(manifest.DatasetIdentity);
        result.Days.Should().HaveCount(2);
        result.Days!.Count(day => day.Effect is null).Should().Be(failing == 7 ? 1 : 0);
        (failing == 7 ? result.Days![1].Error : string.Join(" ", result.Warnings!)).Should().Contain("synthetic failure");
        (result.AllDaysEffect is null).Should().Be(failing == 5);
    }

    [Fact]
    public async Task Cancellation_StopsTheStudy()
    {
        var both = await BothAsync("both", LosingDip);
        using var stop = new CancellationTokenSource();
        var engines = 0;
        var research = Research(both, () =>
        {
            if (Interlocked.Increment(ref engines) == 5)
                stop.Cancel();
        });

        var run = () => research.DecisiveDaysAsync(new(Request(BuyTheDip()), "ALPHA", "BETA"), stop.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        engines.Should().BeLessThan(10);
    }

    /// <summary>
    /// The value test: does the study name a short list on a less convenient history? A year of
    /// random-walk prices from two sources that differ by up to 3 bp every day and by 50 to 300 bp
    /// on twelve days, traded by the stock mean-reversion example with its default costs. Seed 1 is
    /// the recorded study in docs/engineering/strategy-builder-research-evidence.md; the other
    /// nineteen show whether it was luck.
    /// </summary>
    [Fact]
    public async Task ValueTest_OnSyntheticDisputedYears_NamesAShortListMoreOftenThanNot()
    {
        _sessions = Weekdays(new DateOnly(2021, 1, 4), 252);
        var mostlyTogether = 0;
        for (var seed = 1; seed <= 20; seed++)
        {
            var result = await YearAsync(seed);
            var changed = result.Days!.Where(day => day.Agreement != StrategyBuilderProviderAgreement.Identical).ToArray();
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"seed {seed}: ALPHA {result.BaseNetPnl:0.00}, BETA {result.OtherNetPnl:0.00}, difference {result.TotalDifference:0.00}; {changed.Length} of 12 days changed the result: {string.Join(", ", changed.Select(day => $"{day.Date:yyyy-MM-dd} {day.Effect:0.00}"))}; own {result.SumOfDayEffects:0.00}, together {result.ActingTogether:0.00}, outside {result.OutsideDisputedDays:0.00}"));
            Reconciles(result);
            if (Math.Abs(result.ActingTogether!.Value) > result.Days!.Max(day => Math.Abs(day.Effect!.Value)))
                mostlyTogether++;
            if (seed == 1)
                changed.Select(day => day.Date).Should().Equal(new DateOnly(2021, 7, 23), new DateOnly(2021, 4, 26));
        }

        // The rule for removing the study: days that matter mostly in combination.
        mostlyTogether.Should().BeLessThan(10);
    }

    private async Task<StrategyBuilderDecisiveDaysResponse> YearAsync(int seed)
    {
        var random = new Random(seed);
        var closes = new decimal[_sessions.Count];
        var noise = new decimal[_sessions.Count];
        var price = 100d;
        for (var i = 0; i < closes.Length; i++)
        {
            price *= 1d + (random.NextDouble() - 0.5d) * 0.04d;
            closes[i] = Math.Round((decimal)price, 2);
            noise[i] = (decimal)((random.NextDouble() - 0.5d) * 0.0006d);
        }

        foreach (var day in Enumerable.Range(0, closes.Length).OrderBy(_ => random.Next()).Take(12).ToArray())
            noise[day] = (decimal)((0.005d + random.NextDouble() * 0.025d) * (random.Next(2) == 0 ? 1 : -1));
        (decimal, decimal) Bar(string source, int session)
        {
            var close = source == "BETA" ? Math.Round(closes[session] * (1m + noise[session]), 4) : closes[session];
            return (session == 0 ? close : closes[session - 1], close);
        }

        var both = await BothAsync($"year-{seed}", Bar);
        var request = new StrategyBuilderBacktestRequest(
            StrategyDefinitionExamples.MeanReversionDip("DIP"), _sessions[0], _sessions[^1],
            CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly);
        var result = await Research(both).DecisiveDaysAsync(new(request, "ALPHA", "BETA"));
        result.Error.Should().BeNull();
        result.DisputedDays.Should().Be(12);
        return result;
    }

    private static void Reconciles(StrategyBuilderDecisiveDaysResponse result) =>
        (result.SumOfDayEffects + result.ActingTogether + result.OutsideDisputedDays).Should().Be(result.TotalDifference);

    private static void FailOn(int engine, ref int engines)
    {
        if (Interlocked.Increment(ref engines) == engine)
            throw new InvalidOperationException("synthetic failure");
    }

    /// <summary>
    /// 100 throughout, except: session 10 closes at 94 for ALPHA and 96 for BETA, 11 closes at 96,
    /// 12 to 16 at 95.50, session 20 closes at 96 for ALPHA and 94 for BETA, and 21 at 96.
    /// </summary>
    private static (decimal Open, decimal Close) LosingDip(string source, int session)
    {
        var price = session switch
        {
            10 => source == "ALPHA" ? 94m : 96m,
            11 or 21 => 96m,
            >= 12 and <= 16 => 95.5m,
            20 => source == "ALPHA" ? 96m : 94m,
            _ => 100m
        };
        return (price, price);
    }

    private static (decimal Open, decimal Close) Rising(string source, int session) => (50m + session, 50m + session);

    private static StrategyDefinition BuyTheDip(string entry = "X.close < 95") => new()
    {
        Name = "Buy the dip",
        Instruments = [new() { Alias = "X", Symbol = "DIP" }],
        Rules =
        [
            new()
            {
                Name = "dip",
                Entry = entry,
                Notional = "0.5 * portfolio_value",
                Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                Exits = [new() { Reason = "time", When = "holding_days >= 3" }]
            }
        ]
    };

    private StrategyBuilderBacktestRequest Request(StrategyDefinition definition) =>
        new(definition, _sessions[0], _sessions[^1], MaxParticipationRate: 0m, CommissionPerShare: 0m, CommissionMinimum: 0m,
            SlippageBasisPoints: 0m, CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly);

    private static StrategyBuilderBacktestService Service(string root, Action? opening = null, DateOnly? exDate = null) =>
        new(_ =>
        {
            opening?.Invoke();
            return new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(root, new StorageOptions()),
                corporateActionAdjustment: exDate is { } date ? Dividend(date) : null);
        }, root);

    private static StrategyBuilderResearchService Research(string root, Action? opening = null, DateOnly? exDate = null) =>
        new(Service(root, opening, exDate));

    private static CorporateActionAdjustmentService Dividend(DateOnly exDate)
    {
        var master = new OneDividend(exDate);
        return new(master, master, NullLogger<CorporateActionAdjustmentService>.Instance);
    }

    /// <summary>A Security Master that knows one instrument, paying 0.50 on <paramref name="exDate"/>.</summary>
    private sealed class OneDividend(DateOnly exDate) : ISecurityCorporateActionsQueryService, ISecurityResolver
    {
        private static readonly Guid Security = new("11111111-1111-1111-1111-111111111111");

        public Task<Guid?> ResolveAsync(ResolveSecurityRequest request, CancellationToken ct = default) => Task.FromResult<Guid?>(Security);

        public Task<IReadOnlyList<CorporateActionDto>> GetCorporateActionsAsync(Guid securityId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CorporateActionDto>>(
                [new(Security, Security, "Dividend", exDate, null, 0.5m, "USD", null, null, null, null, null, null, null)]);
    }

    private async Task<string> BothAsync(string name, Func<string, int, (decimal Open, decimal Close)> bar)
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        await StoreAsync(root, "DIP", "ALPHA", bar);
        await StoreAsync(root, "DIP", "BETA", bar);
        return root;
    }

    /// <summary>One source's store in which the given days' bars were written from the other source.</summary>
    private async Task<string> OracleRootAsync(
        string from, string to, IReadOnlyCollection<DateOnly> days, Func<string, int, (decimal Open, decimal Close)> bar)
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, $"oracle-{Guid.NewGuid():N}")).FullName;
        await StoreAsync(root, "DIP", from, (_, session) => bar(days.Contains(_sessions[session]) ? to : from, session));
        return root;
    }

    private async Task<StrategyBuilderBacktestResponse> OracleAsync(
        string from, string to, IReadOnlyCollection<DateOnly> days, Func<string, int, (decimal Open, decimal Close)> bar) =>
        await Service(await OracleRootAsync(from, to, days, bar)).RunAsync(Request(BuyTheDip()));

    private async Task StoreAsync(string root, string symbol, string source, Func<string, int, (decimal Open, decimal Close)> bar,
        Func<int, bool>? keep = null, string file = "bars")
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < _sessions.Count; i++)
        {
            if (keep?.Invoke(i) == false)
                continue;
            var (open, close) = bar(source, i);
            csv.Append(CultureInfo.InvariantCulture, $"{_sessions[i]:yyyy-MM-dd},{open},{Math.Max(open, close)},{Math.Min(open, close)},{close},1000000\n");
        }

        using var reader = new StringReader(csv.ToString());
        var bars = CsvHistoricalBarImporter.Parse(reader, symbol, source, HistoricalPriceBasis.Raw);
        var directory = Directory.CreateDirectory(Path.Combine(root, symbol, "HistoricalBar")).FullName;
        await File.WriteAllLinesAsync(
            Path.Combine(directory, $"{file}_{source.ToLowerInvariant()}_{_sessions[0]:yyyy-MM-dd}.jsonl"),
            bars.Select(item => JsonSerializer.Serialize(
                MarketEvent.HistoricalBar(item.ToTimestampUtc(), item.Symbol, item, source, item.SequenceNumber),
                MarketDataJsonContext.HighPerformanceOptions)));
    }

    private static List<DateOnly> Weekdays(DateOnly start, int count) =>
        [.. Enumerable.Range(0, count * 2).Select(start.AddDays).Where(day => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).Take(count)];
}
