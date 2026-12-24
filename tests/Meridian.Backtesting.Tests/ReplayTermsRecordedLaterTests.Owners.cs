using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Backtesting;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage;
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

    private async Task<List<decimal>> AdjustedClosesAsync(FakeSecurityMaster master, string symbol)
    {
        var adjustment = new CorporateActionAdjustmentService(master, new OwnersResolver(master), NullLogger<CorporateActionAdjustmentService>.Instance);
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_root, new StorageOptions()), master, adjustment);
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
        BacktestCorporateActionMode mode = BacktestCorporateActionMode.Legacy)
    {
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<ISecurityMasterQueryService>(master)
            .AddSingleton<ISecurityResolver>(new OwnersResolver(master))
            .AddMeridianBacktesting().BuildServiceProvider();
        var request = new BacktestRequest(From, To, [symbol], InitialCash: 2_000_000m, DataRoot: _root, CommissionKind: BacktestCommissionKind.Free)
        {
            CorporateActionMode = mode,
            PopulateAssetEventsFromSecurityMaster = explicitPopulation,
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
