using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Backtesting;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Backtesting.Tests;

/// <summary>Whose terms and corporate actions a replay uses when the ticker's record names more than one security.</summary>
public sealed partial class ReplayTermsRecordedLaterTests
{
    private static readonly DateOnly SplitDay = new(2020, 8, 31);

    [Theory]
    [InlineData("Equity", true)]
    [InlineData("Bond", false)]
    public async Task RetiredHolder_IsNotTheOwner_OnceTheTickerIsRecordedForAnother(string later, bool runs)
    {
        // The first company was delisted in 2015 and its ticker was never ended. The bars are the second one's.
        WriteBars("REUSE", 98m);
        var master = new FakeSecurityMaster();
        var retired = master.Add("REUSE", status: SecurityStatusDto.Inactive, endedAt: new DateOnly(2015, 1, 1));
        master.WithAction(retired, CorporateActionEventTypes.StockSplit, SplitDay, splitRatio: 4m)
            .RecordedOn(retired, new DateOnly(2012, 1, 1), (Issued, "Equity", new { }, null));
        var current = master.AddClaimant("REUSE", later);
        master.RecordedOn(current, Loaded, (Loaded, later, new { }, null)).TickerDated(current, Loaded);

        if (!runs)
        {
            await FluentActions.Awaiting(() => RunAsync(master, "REUSE", 10)).Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*2 securities*Bond*not assumed to be shares*");
            (await PreflightAsync(master, "REUSE")).Status.Should().Be(BacktestPreflightCheckStatusDto.Failed);
            return;
        }

        var result = await RunAsync(master, "REUSE", 10);
        result.EngineMetadata!.InputCoverage!.SecurityInputs!.Single().SecurityId.Should().BeNull();
        result.BiasDisclosure!.Items.Should().ContainSingle(item => item.Code == "security-owner-unknown");
        result.Snapshots[^1].Positions["REUSE"].Quantity.Should().Be(10, "the split belongs to a company that was gone");

        await FluentActions.Awaiting(() => RunHostAsync(master, "REUSE", 10, mode: BacktestCorporateActionMode.RawPricesWithCanonicalEvents))
            .Should().ThrowAsync<InvalidOperationException>("canonical events are read by ticker, which still names the first company")
            .WithMessage("*certain security for every ticker*");
    }

    [Fact]
    public void RetiredHolders_LastOneWins_AndMergedDuplicatesAreNotAnotherHolder()
    {
        static DateTimeOffset On(int year) => new(year, 1, 1, 0, 0, 0, TimeSpan.Zero);
        static SecurityIdentityClaimWindow Retired(Guid id, int from, int ended, Guid? into = null) =>
            new(id, false, On(from), null) { SecurityEndedAt = On(ended), MergedInto = into is { } survivor ? new(survivor, true) : null };
        var (first, second, survivor) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        SecurityIdentityClaims.InWindow([Retired(first, 2000, 2010), Retired(second, 2011, 2015)], On(2020), On(2021))
            .Should().Equal(new SecurityIdentityClaim(second, false));
        SecurityIdentityClaims.InWindow([Retired(first, 2000, 2010), new(second, true, On(2011), On(2012))], On(2020), On(2021))
            .Should().BeEmpty("the ticker passed on and was given up again");
        SecurityIdentityClaims.InWindow([Retired(first, 2000, 2010, survivor), new(survivor, true, On(2025), null)], On(2020), On(2021))
            .Should().Equal(new SecurityIdentityClaim(first, false));
    }

    [Theory]
    [InlineData(BacktestCorporateActionMode.Legacy, false)]
    [InlineData(BacktestCorporateActionMode.Legacy, true)]
    [InlineData(BacktestCorporateActionMode.RawPricesWithCanonicalEvents, false)]
    public async Task ActionsStoredOnTheMergedDuplicate_AreAppliedOnce(BacktestCorporateActionMode mode, bool storedOnBoth)
    {
        WriteBars("DUPE", 100m);
        var (master, duplicate, survivor) = MergedPair("DUPE");
        master.WithAction(duplicate, CorporateActionEventTypes.Dividend, SplitDay, cashPerShare: 5m);
        if (storedOnBoth)
            master.WithAction(survivor, CorporateActionEventTypes.Dividend, SplitDay, cashPerShare: 5m);

        var result = await RunHostAsync(master, "DUPE", 1_000, mode: mode);

        result.EngineMetadata!.InputCoverage!.SecurityInputs!.Single().SecurityId.Should().Be(survivor);
        var spent = 1_000m * result.Fills.Single().FillPrice;
        result.Snapshots[^1].Cash.Should().Be(2_000_000m - spent + 5_000m);
    }

    [Fact]
    public async Task ActionsThatDifferBetweenMergedDuplicates_AreRefused()
    {
        WriteBars("DUPE", 100m);
        var (master, duplicate, survivor) = MergedPair("DUPE");
        master.WithAction(duplicate, CorporateActionEventTypes.Dividend, SplitDay, cashPerShare: 5m)
            .WithAction(survivor, CorporateActionEventTypes.Dividend, SplitDay, cashPerShare: 6m);

        await FluentActions.Awaiting(() => RunAsync(master, "DUPE", 1)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*merged*differ*");
    }

    [Theory]
    [InlineData(false, 40L)]
    [InlineData(true, 10L)]
    public async Task SplitRevisedOnTheSurvivor_IsNotAppliedAgainFromTheMergedDuplicate(bool cancelled, long expected)
    {
        var corrected = SplitDay.AddDays(-1);
        WriteBars("DUPE", 400m, splitOn: cancelled ? null : corrected, after: 100m);
        var (master, duplicate, survivor) = MergedPair("DUPE");
        // Feeds state no currency on a split; a split entered by hand may carry one.
        master.WithAction(duplicate, CorporateActionEventTypes.StockSplit, SplitDay, splitRatio: 4m, currency: null)
            .WithAction(survivor, CorporateActionEventTypes.StockSplit, SplitDay, splitRatio: 4m)
            .ReviseLastAction(survivor, cancelled ? SplitDay : corrected, cancelled ? CorporateActionLifecycleStates.Cancelled : CorporateActionLifecycleStates.Confirmed);

        var result = await RunAsync(master, "DUPE", 10);

        result.Snapshots[^1].Positions["DUPE"].Quantity.Should().Be(expected);
    }

    [Fact]
    public async Task SplitCorrectedOnTheSurvivor_IsRefused_WhenTheRunIsBoundToTheDuplicate()
    {
        // The survivor's ticker is dated from its load, so in 2020 only the duplicate carried it.
        WriteBars("DUPE", 400m, splitOn: SplitDay, after: 100m);
        var (master, duplicate, survivor) = MergedPair("DUPE");
        master.TickerDated(survivor, Loaded)
            .WithAction(duplicate, CorporateActionEventTypes.StockSplit, SplitDay, splitRatio: 4m)
            .WithAction(survivor, CorporateActionEventTypes.StockSplit, SplitDay, splitRatio: 4m)
            .ReviseLastAction(survivor, SplitDay.AddDays(-1));

        await FluentActions.Awaiting(() => RunAsync(master, "DUPE", 10)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*merged*differ*");
    }

    [Fact]
    public async Task SplitOnlyAnnouncedOnTheSurvivor_DoesNotHideTheDuplicatesConfirmedOne()
    {
        WriteBars("DUPE", 400m, splitOn: SplitDay, after: 100m);
        var (master, duplicate, survivor) = MergedPair("DUPE");
        master.WithAction(duplicate, CorporateActionEventTypes.StockSplit, SplitDay, splitRatio: 4m)
            .WithAction(survivor, CorporateActionEventTypes.StockSplit, SplitDay, splitRatio: 4m, state: CorporateActionLifecycleStates.Announced);

        (await RunAsync(master, "DUPE", 10)).Snapshots[^1].Positions["DUPE"].Quantity.Should().Be(40);
    }

    [Fact]
    public async Task ActionsStoredOnTheSurvivor_AreApplied_WhenItsTickerStartsDuringTheRun()
    {
        WriteBars("DUPE", 100m);
        var (master, _, survivor) = MergedPair("DUPE");
        master.TickerDated(survivor, From.AddDays(1)).WithAction(survivor, CorporateActionEventTypes.Dividend, SplitDay, cashPerShare: 5m);

        var result = await RunAsync(master, "DUPE", 1_000);

        result.Snapshots[^1].Cash.Should().Be(2_000_000m - 1_000m * result.Fills.Single().FillPrice + 5_000m);
    }

    [Fact]
    public async Task AdjustedPrices_UseTheSplitOfAMergedDuplicate()
    {
        WriteBars("DUPE", 400m, splitOn: SplitDay, after: 100m);
        var (master, duplicate, _) = MergedPair("DUPE");
        master.WithAction(duplicate, CorporateActionEventTypes.StockSplit, SplitDay, splitRatio: 4m);

        (await AdjustedClosesAsync(master, "DUPE")).Should().HaveCount(5).And.OnlyContain(close => close == 100m);
    }

    [Fact]
    public async Task AdjustedPrices_UseTheSplitOfAnImportedSecurity()
    {
        WriteBars("LATE", 400m, splitOn: SplitDay, after: 100m);
        var master = new FakeSecurityMaster();
        var id = master.Add("LATE");
        master.WithAction(id, CorporateActionEventTypes.StockSplit, SplitDay, splitRatio: 4m)
            .RecordedOn(id, Loaded, (Loaded, "Equity", new { }, null)).TickerDated(id, Loaded);

        (await AdjustedClosesAsync(master, "LATE")).Should().HaveCount(5).And.OnlyContain(close => close == 100m);
    }

    [Fact]
    public async Task AdjustedPrices_UseTheSplitOfASecurityDelistedDuringTheRun_WhoseTickerWasReused()
    {
        WriteBars("GONE", 400m, splitOn: new DateOnly(2020, 8, 29), after: 100m);
        var master = new FakeSecurityMaster();
        var owner = master.Add("GONE", status: SecurityStatusDto.Inactive, endedAt: new DateOnly(2020, 8, 30));
        master.WithAction(owner, CorporateActionEventTypes.StockSplit, new DateOnly(2020, 8, 29), splitRatio: 4m);
        master.TickerDated(master.AddClaimant("GONE"), new DateOnly(2025, 1, 1));

        (await AdjustedClosesAsync(master, "GONE")).Should().HaveCount(5).And.OnlyContain(close => close == 100m);

        // A caller without a run has only the bars to say when the ticker mattered.
        var plan = await Adjustment(master).PrepareAsync([RawBar("GONE", From, 400m)], "GONE", Utc(To));
        plan.Evidence.Decisions.Should().ContainSingle(decision => decision.SecurityId == owner && decision.Outcome == "Split");
        plan.Apply(RawBar("GONE", From, 400m)).Close.Should().Be(100m);
    }

    [Fact]
    public async Task StreamedPrices_UseTheSplitOfTheOnlyHolder_AfterItGaveTheTickerUp()
    {
        var master = new FakeSecurityMaster();
        var owner = master.Add("QUIT");
        master.TickerDated(owner, Issued, to: new DateOnly(2020, 9, 30))
            .WithAction(owner, CorporateActionEventTypes.StockSplit, SplitDay, splitRatio: 4m);

        var closes = new List<decimal>();
        await foreach (var bar in Adjustment(master).AdjustAsync(Bars(), "QUIT"))
            closes.Add(bar.Close);

        closes.Should().Equal(100m, 100m);

        static async IAsyncEnumerable<HistoricalBar> Bars()
        {
            await Task.Yield();
            yield return RawBar("QUIT", From, 400m);
            yield return RawBar("QUIT", SplitDay, 100m);
        }
    }

    [Fact]
    public async Task AdjustedPrices_AreRefused_WhenTheBarsSpanTwoHolders_AndNobodyHoldsTheTickerNow()
    {
        var master = new FakeSecurityMaster();
        master.TickerDated(master.Add("TWICE"), Issued, to: new DateOnly(2020, 8, 29));
        master.TickerDated(master.AddClaimant("TWICE"), new DateOnly(2020, 8, 29), to: new DateOnly(2020, 8, 31));

        await FluentActions.Awaiting(() => Adjustment(master).AdjustAsync(new[] { RawBar("TWICE", From, 400m), RawBar("TWICE", new DateOnly(2020, 8, 30), 100m) }, "TWICE"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*TWICE*2 securities*");
        (await Adjustment(master).AdjustAsync(new[] { RawBar("TWICE", From, 400m) }, "TWICE"))
            .Should().ContainSingle("only the first holder had the ticker on this day").Which.Close.Should().Be(400m);
    }

    [Fact]
    public async Task FixedRecordCutoff_IsRefused_WhenAMergedDuplicateHasActions()
    {
        WriteBars("DUPE", 100m);
        var (master, duplicate, _) = MergedPair("DUPE");
        master.WithAction(duplicate, CorporateActionEventTypes.StockSplit, SplitDay, splitRatio: 4m);
        var adjustment = new CorporateActionAdjustmentService(master, new OwnersResolver(master), NullLogger<CorporateActionAdjustmentService>.Instance);

        await FluentActions.Awaiting(() => adjustment.PrepareResearchAsync([], "DUPE", Utc(To), new CorporateActionInformation(DateTimeOffset.UtcNow)))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*merged*");
    }

    [Fact]
    public async Task Warmup_IsKept_WhenTheEarlierHolderWasMergedIntoTheCurrentOne()
    {
        WriteBars("DUPE", 100m);
        var (master, _, survivor) = MergedPair("DUPE");
        master.TickerDated(survivor, new DateOnly(2020, 8, 30));
        var strategy = new RecordBars();

        var result = await Engine(master).RunAsync(new BacktestRequest(new DateOnly(2020, 8, 30), To, ["DUPE"], DataRoot: _root) { WarmupFrom = From }, strategy);

        strategy.WarmupDates.Should().StartWith(From);
        result.BiasDisclosure!.Items.Single(item => item.Code == "warm-up").Detail.Should().NotContain("named another security");
    }

    [Fact]
    public async Task WarmupShortenedToTheCurrentOwner_ReadsItsWholeSeriesDownload()
    {
        // The new company's adjusted series was downloaded again after a split. The download starts with the
        // company, which is later than the warm-up asked for but covers every session the run reads.
        var owned = From.AddDays(1);
        static HistoricalBar Bar(DateOnly date, decimal price) =>
            new("TWIN", date, price, price, price, price, 100_000_000L, "stooq", date.DayNumber, PriceBasis: HistoricalPriceBasis.SplitAdjusted);
        DateOnly[] days = [.. Enumerable.Range(0, To.DayNumber - From.DayNumber + 1).Select(From.AddDays)];
        HistoricalBar[] again = [.. days.Where(day => day >= owned).Select(day => Bar(day, 100m))];
        var writer = new JsonlBackfillBarWriter(_root);
        foreach (var day in days.Where(static day => day != To))
            await writer.WriteAsync(DataGranularity.Daily, [Bar(day, 400m)], "stooq");
        foreach (var bar in again)
            await writer.WriteAsync(DataGranularity.Daily, [bar], "stooq");
        await writer.RecordDownloadAsync("job-1", owned, DateOnly.FromDateTime(DateTime.UtcNow), again, "stooq");
        var master = new FakeSecurityMaster { ReportsOwners = true };
        master.Add("TWIN");
        master.Reassign("TWIN", owned);
        var strategy = new RecordBars();

        await Engine(master).RunAsync(new BacktestRequest(To.AddDays(-1), To, ["TWIN"], DataRoot: _root) { WarmupFrom = From }, strategy);

        strategy.WarmupDates.Should().StartWith(owned);
        strategy.Closes.Should().OnlyContain(close => close == 100m, "one series must not mix two price scales");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunStartingBeforeTheOwnersTicker_NeverAppliesALaterHoldersActions(bool explicitPopulation)
    {
        WriteBars("GAP", 100m);
        var master = new FakeSecurityMaster();
        var owner = master.Add("GAP", status: SecurityStatusDto.Inactive, endedAt: new DateOnly(2020, 12, 1));
        master.TickerDated(owner, From.AddDays(1), to: From.AddDays(3));
        var later = master.AddClaimant("GAP");
        master.TickerDated(later, new DateOnly(2020, 10, 30));
        master.WithAction(later, CorporateActionEventTypes.StockSplit, SplitDay, splitRatio: 4m)
            .WithAction(owner, CorporateActionEventTypes.Dividend, new DateOnly(2020, 8, 29), cashPerShare: 1m);

        var result = await RunHostAsync(master, "GAP", 10, explicitPopulation: explicitPopulation);

        result.EngineMetadata!.InputCoverage!.SecurityInputs!.Single().SecurityId.Should().Be(owner);
        result.Snapshots[^1].Positions["GAP"].Quantity.Should().Be(10, "the split is another security's");
        result.CashFlows.OfType<AssetEventCashFlow>().Should().ContainSingle(flow => flow.Amount == 10m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedDividend_IsPaid_InBothPopulationModes(bool explicitPopulation)
    {
        WriteBars("PAYS", 100m);
        var master = new FakeSecurityMaster();
        var id = master.Add("PAYS");
        master.WithAction(id, CorporateActionEventTypes.Dividend, SplitDay, cashPerShare: 5m)
            .RecordedOn(id, Loaded, (Loaded, "Equity", new { }, null)).TickerDated(id, Loaded);

        var result = await RunHostAsync(master, "PAYS", 1_000, explicitPopulation: explicitPopulation);

        result.Snapshots[^1].Cash.Should().Be(2_000_000m - 1_000m * result.Fills.Single().FillPrice + 5_000m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenameBeforeTheLoad_IsAlreadyInTheTicker_AndIsDisclosed(bool explicitPopulation)
    {
        // Imported with its present ticker only, so the bars carry that ticker on both sides of the rename.
        WriteBars("META", 100m);
        var master = new FakeSecurityMaster();
        var id = master.Add("META");
        master.WithAction(id, CorporateActionEventTypes.SymbolChange, new DateOnly(2020, 8, 29))
            .WithAction(id, CorporateActionEventTypes.Dividend, SplitDay, cashPerShare: 5m)
            .TickerDated(id, Loaded).RecordedOn(id, Loaded, (Loaded, "Equity", new { }, null));

        var result = await RunHostAsync(master, "META", 1_000, explicitPopulation: explicitPopulation);

        result.Snapshots[^1].Positions["META"].Quantity.Should().Be(1_000);
        result.Snapshots[^1].Cash.Should().Be(2_000_000m - 1_000m * result.Fills.Single().FillPrice + 5_000m, "later actions still apply");
        result.BiasDisclosure!.Items.Should().ContainSingle(item => item.Code == "symbol-change-not-replayed")
            .Which.Detail.Should().Contain("META").And.Contain("2020-08-29");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BenchmarkRenameBeforeTheLoad_IsUnavailable_NotAssumed(bool explicitPopulation)
    {
        WriteBars("OWNS", 100m);
        WriteBars("META", 100m);
        var master = new FakeSecurityMaster();
        master.Add("OWNS");
        var id = master.Add("META");
        master.WithAction(id, CorporateActionEventTypes.SymbolChange, new DateOnly(2020, 8, 29))
            .TickerDated(id, Loaded).RecordedOn(id, Loaded, (Loaded, "Equity", new { }, null));

        var result = await RunHostAsync(master, "OWNS", 10, explicitPopulation: explicitPopulation, benchmark: "META");

        result.Metrics.BenchmarkRelative!.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
        result.Metrics.BenchmarkRelative.UnavailableReason.Should().Contain("Cannot verify the historical ticker for benchmark META");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task BenchmarkTickerHeldByTwoSecurities_IsUnavailable_NotOneSeries(bool explicitPopulation, bool applyStored)
    {
        WriteBars("OWNS", 100m);
        WriteBars("SHARED", 100m);
        var master = new FakeSecurityMaster();
        master.Add("OWNS");
        var first = master.Add("SHARED");
        master.TickerDated(first, Issued, to: From.AddDays(2));
        var second = master.AddClaimant("SHARED");
        master.TickerDated(second, From.AddDays(2));

        var result = await RunHostAsync(master, "OWNS", 10, explicitPopulation: explicitPopulation, benchmark: "SHARED", applyStored: applyStored);

        var benchmark = result.Metrics.BenchmarkRelative!;
        benchmark.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
        benchmark.UnavailableReason.Should().Contain(first.ToString()).And.Contain(second.ToString());
        benchmark.BenchmarkTotalReturn.Should().BeNull();
        result.Snapshots[^1].Positions["OWNS"].Quantity.Should().Be(10, "the benchmark never fails the run");
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, true, true)]
    public async Task BenchmarkTermsRecordedLater_AreDisclosed_AndAnUnverifiedTickerOrAStrictRunLeavesItUnmeasured(
        bool explicitPopulation, bool strict, bool canonical, bool tickerRecordedLater)
    {
        var to = From.AddDays(40);
        WriteBars("OWNS", 100m, to: to);
        WriteBars("INDEX", 100m, to: to);
        var master = new FakeSecurityMaster();
        master.Add("OWNS");
        var id = master.Add("INDEX");
        master.WithAction(id, CorporateActionEventTypes.Dividend, SplitDay, cashPerShare: 5m)
            .TickerDated(id, tickerRecordedLater ? Loaded : Issued).RecordedOn(id, Loaded, (Issued, "Equity", new { }, null));

        // A strict run refuses the traded symbol first when its own terms were recorded late; OWNS was recorded in time.
        var result = await RunHostAsync(master, "OWNS", 10, explicitPopulation: explicitPopulation, benchmark: "INDEX", strict: strict, to: to,
            mode: canonical ? BacktestCorporateActionMode.RawPricesWithCanonicalEvents : BacktestCorporateActionMode.Legacy);

        var benchmark = result.Metrics.BenchmarkRelative!;
        var disclosed = result.BiasDisclosure!.Items.Where(item => item.Code == "benchmark-terms-recorded-later").ToArray();
        if (strict || tickerRecordedLater)
        {
            benchmark.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
            benchmark.UnavailableReason.Should().Contain("INDEX");
            benchmark.BenchmarkTotalReturn.Should().BeNull();
            disclosed.Should().BeEmpty("no number was reported");
        }
        else
        {
            benchmark.Status.Should().Be(BenchmarkMetricsStatuses.Available, benchmark.UnavailableReason);
            benchmark.BenchmarkTotalReturn.Should().BeApproximately(0.05, 1e-9, "the dividend is reinvested");
            disclosed.Should().ContainSingle().Which.Detail.Should().Contain("INDEX");
        }

        result.EngineMetadata!.InputCoverage!.SecurityInputs!.Should().ContainSingle("the benchmark is not one of the run's inputs");
        result.Snapshots[^1].Positions["OWNS"].Quantity.Should().Be(10);
    }

    [Fact]
    public async Task CanonicalBenchmark_NeverTakesAnotherCompanysActions()
    {
        // The first holder gave the ticker up mid-run; the lookup on the last day answers with a later holder.
        WriteBars("OWNS", 100m);
        WriteBars("REUSED", 100m);
        var master = new FakeSecurityMaster();
        master.Add("OWNS");
        var first = master.Add("REUSED", status: SecurityStatusDto.Inactive, endedAt: new DateOnly(2020, 12, 1));
        master.TickerDated(first, Issued, to: From.AddDays(2));
        var later = master.AddClaimant("REUSED");
        master.TickerDated(later, new DateOnly(2020, 10, 30));
        master.WithAction(later, CorporateActionEventTypes.Dividend, SplitDay, cashPerShare: 5m);

        var result = await RunHostAsync(master, "OWNS", 10, benchmark: "REUSED", mode: BacktestCorporateActionMode.RawPricesWithCanonicalEvents);

        result.Metrics.BenchmarkRelative!.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
        result.Metrics.BenchmarkRelative.BenchmarkTotalReturn.Should().BeNull();
    }

    [Fact]
    public async Task RenameToTheSameTicker_IsStillRefused_WhenTheTickerIsRecordedForThatDay()
    {
        WriteBars("SAME", 100m);
        var master = new FakeSecurityMaster();
        var id = master.Add("SAME");
        master.WithAction(id, CorporateActionEventTypes.SymbolChange, new DateOnly(2020, 8, 29))
            .RecordedOn(id, Loaded, (Issued, "Equity", new { }, null));

        await FluentActions.Awaiting(() => RunAsync(master, "SAME", 1)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*unchanged at the effective date*");
    }

    private static CorporateActionAdjustmentService Adjustment(FakeSecurityMaster master) =>
        new(master, new OwnersResolver(master), NullLogger<CorporateActionAdjustmentService>.Instance);

    private static HistoricalBar RawBar(string symbol, DateOnly date, decimal price) =>
        new(symbol, date, price, price, price, price, 100_000_000L, "test", 1L, PriceBasis: HistoricalPriceBasis.Raw);

    private async Task<List<decimal>> AdjustedClosesAsync(FakeSecurityMaster master, string symbol)
    {
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_root, new StorageOptions()), master, Adjustment(master));
        var strategy = new RecordBars();
        await engine.RunAsync(new BacktestRequest(From, To, [symbol], DataRoot: _root) { ApplyStoredCorporateActions = false }, strategy);
        return strategy.Closes;
    }

    private static (FakeSecurityMaster Master, Guid Duplicate, Guid Survivor) MergedPair(string ticker)
    {
        var master = new FakeSecurityMaster();
        var duplicate = master.Add(ticker);
        var survivor = master.AddClaimant(ticker);
        master.Merge(duplicate, survivor);
        return (master, duplicate, survivor);
    }

    /// <summary>Runs through the registered engine, which chooses the action source for each population mode.</summary>
    private async Task<BacktestResult> RunHostAsync(FakeSecurityMaster master, string symbol, long quantity, bool explicitPopulation = false,
        BacktestCorporateActionMode mode = BacktestCorporateActionMode.Legacy, string? benchmark = null, bool applyStored = true, bool strict = false, DateOnly? to = null)
    {
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<ISecurityMasterQueryService>(master)
            .AddSingleton<ISecurityResolver>(new OwnersResolver(master))
            .AddMeridianBacktesting().BuildServiceProvider();
        var request = new BacktestRequest(From, to ?? To, [symbol], InitialCash: 2_000_000m, DataRoot: _root, CommissionKind: BacktestCommissionKind.Free)
        {
            CorporateActionMode = mode,
            PopulateAssetEventsFromSecurityMaster = explicitPopulation,
            ApplyStoredCorporateActions = applyStored,
            BenchmarkSymbol = benchmark,
            RequireTermsRecordedByEnd = strict,
            AdjustForCorporateActions = false
        };
        return await services.GetRequiredService<Func<BacktestRequest, BacktestEngine>>()(request).RunAsync(request, new BuyOnce(symbol, quantity));
    }

    /// <summary>Resolves from the same windows as the query service, as the PostgreSQL resolver does.</summary>
    private sealed class OwnersResolver(FakeSecurityMaster master) : ISecurityResolver
    {
        public async Task<Guid?> ResolveAsync(ResolveSecurityRequest request, CancellationToken ct = default)
        {
            var at = request.AsOfUtc ?? DateTimeOffset.UtcNow;
            return await master.FindTickerOwnersAsync(request.IdentifierValue, at, at, ct) is [var only] ? only.SecurityId : null;
        }

        public Task<IReadOnlyList<SecurityIdentityClaimWindow>?> FindClaimWindowsAsync(SecurityIdentifierKind kind, string value, CancellationToken ct = default) =>
            master.FindClaimWindowsAsync(kind, value, ct);
    }
}
