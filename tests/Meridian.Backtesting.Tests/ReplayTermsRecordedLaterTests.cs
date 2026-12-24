using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Api;
using Meridian.Contracts.Backtesting;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Platform.Scheduling;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// A replay of years before a security was loaded. The as-of lookup finds its owner and no recorded
/// event; the run used to treat a bond as shares, at 100 times its cost, and drop stored splits.
/// </summary>
public sealed partial class ReplayTermsRecordedLaterTests : IDisposable
{
    private static readonly DateOnly From = new(2020, 8, 27);
    private static readonly DateOnly To = new(2020, 8, 31);
    private static readonly DateOnly Loaded = new(2026, 3, 2);
    private static readonly DateOnly Issued = new(2010, 1, 1);
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-late-terms-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Bond_LoadedAfterTheReplay_CostsPercentOfPar_AndSaysTermsWereRecordedLater()
    {
        WriteBars("BOND", 98m);
        var master = new FakeSecurityMaster();
        var id = master.Add("BOND", "Bond");
        master.RecordedOn(id, Loaded, (Issued, "Bond", new { par = 1000m, couponRate = 5m }, 0.01m));

        var result = await RunAsync(master, "BOND", 10_000);

        var fill = result.Fills.Should().ContainSingle().Which;
        (2_000_000m - result.Snapshots[^1].Cash).Should().Be(10_000m * fill.FillPrice / 100m, "10,000 face near 98 costs about $9,800, not $980,000");
        result.BiasDisclosure!.SymbolsMissingFromSecurityMaster.Should().BeEmpty();
        result.BiasDisclosure.Items.Should().ContainSingle(item => item.Code == "security-terms-recorded-later")
            .Which.Detail.Should().Contain("BOND (recorded 2026-03-02)").And.Contain("2020-08-31");
        var input = result.EngineMetadata!.InputCoverage!.SecurityInputs!.Single();
        input.SecurityId.Should().Be(id);
        input.LotUnit.Should().Be(SecurityLotUnitKind.FaceValue);
        input.TermsRecordedLater.Should().Be(new ReplayTermsRecordedLater(SecurityAppliedTermsBasis.ValidTime, Utc(Issued), Utc(Loaded)));
    }

    [Fact]
    public async Task ReplayUsesTheVersionValidOnItsDate_NotTheLatest()
    {
        WriteBars("NOTE", 100.13m);
        var master = new FakeSecurityMaster();
        var id = master.Add("NOTE");
        master.RecordedOn(id, Loaded,
            (Issued, "Equity", new { }, 0.05m),
            (new DateOnly(2024, 1, 1), "Bond", new { couponRate = 7m }, 0.01m));

        var result = await RunAsync(master, "NOTE", 10);

        var input = result.EngineMetadata!.InputCoverage!.SecurityInputs!.Single();
        input.StreamVersion.Should().Be(1);
        input.LotUnit.Should().Be(SecurityLotUnitKind.Shares);
        input.TickLookup.Should().Be(ReplayTickLookup.History);
        input.TickChanges.Should().ContainSingle().Which.Should().Be(new ReplayTickChange(Utc(Issued), 0.05m, Utc(Loaded)));
        (result.Fills.Single().FillPrice % 0.05m).Should().Be(0m);
    }

    [Fact]
    public async Task Split_LoadedAfterTheReplay_IsApplied()
    {
        WriteBars("SPLT", 400m, splitOn: new DateOnly(2020, 8, 31), after: 100m);
        var master = new FakeSecurityMaster();
        var id = master.Add("SPLT");
        master.WithAction(id, CorporateActionEventTypes.StockSplit, new DateOnly(2020, 8, 31), splitRatio: 4m)
            .RecordedOn(id, Loaded, (Issued, "Equity", new { }, null));

        var result = await RunAsync(master, "SPLT", 10);

        result.Snapshots[^1].Positions["SPLT"].Quantity.Should().Be(40);
    }

    [Fact]
    public async Task Future_LoadedAfterTheReplay_IsRefused_AndPreflightAgrees()
    {
        WriteBars("ESU0", 3_500m);
        var master = new FakeSecurityMaster();
        master.RecordedOn(master.Add("ESU0", "Future"), Loaded, (Issued, "Future", new { multiplier = 50m }, 0.25m));

        await FluentActions.Awaiting(() => RunAsync(master, "ESU0", 1)).Should().ThrowAsync<NotSupportedException>();
        (await PreflightAsync(master, "ESU0")).Status.Should().Be(BacktestPreflightCheckStatusDto.Failed);
    }

    [Fact]
    public async Task ImportedEquity_WithAnApprovedHistoricalTicker_UsesItsEarliestRecordedTerms_AndSaysSo()
    {
        // The import dates the security from its load; the steward's approved window dates only the ticker.
        WriteBars("XYZ", 100.13m);
        var master = new FakeSecurityMaster();
        var id = master.Add("XYZ");
        master.RecordedOn(id, Loaded, (Loaded, "Equity", new { }, 0.05m)).TickerDated(id, new DateOnly(2015, 1, 1));

        var result = await RunAsync(master, "XYZ", 10);

        result.BiasDisclosure!.SymbolsMissingFromSecurityMaster.Should().BeEmpty();
        var input = result.EngineMetadata!.InputCoverage!.SecurityInputs!.Single();
        input.SecurityId.Should().Be(id);
        (input.TermsRecordedLater!.Basis.ToString(), input.TermsRecordedLater.AppliesFrom, input.TermsRecordedLater.RecordedAt)
            .Should().Be(("EarliestRecorded", Utc(Loaded), Utc(Loaded)));
        (result.Fills.Single().FillPrice % 0.05m).Should().Be(0m, "the grid comes from the same definition");
        result.BiasDisclosure.Items.Single(item => item.Code == "security-terms-recorded-later")
            .Detail.Should().Contain("earliest recorded definition").And.Contain("XYZ (terms from 2026-03-02)").And.NotContain("terms that applied on that date as known");
        (await PreflightAsync(master, "XYZ")).Status.Should().Be(BacktestPreflightCheckStatusDto.Passed);

        await FluentActions.Awaiting(() => RunAsync(master, "XYZ", 1, strict: true)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*not recorded by 2020-08-31*");
        (await PreflightAsync(master, "XYZ", strict: true)).Status.Should().Be(BacktestPreflightCheckStatusDto.Failed);
    }

    [Fact]
    public async Task ImportedBond_WhoseTickerIsDatedFromTheLoad_StillCostsPercentOfPar()
    {
        WriteBars("BOND", 98m);
        var master = new FakeSecurityMaster();
        var id = master.Add("BOND", "Bond");
        master.RecordedOn(id, Loaded, (Loaded, "Bond", new { par = 1000m }, null)).TickerDated(id, Loaded);

        var result = await RunAsync(master, "BOND", 10_000);

        (2_000_000m - result.Snapshots[^1].Cash).Should().Be(10_000m * result.Fills.Single().FillPrice / 100m);
        result.BiasDisclosure!.SymbolsMissingFromSecurityMaster.Should().BeEmpty("the security is recorded");
        result.BiasDisclosure.Items.Single(item => item.Code == "security-terms-recorded-later")
            .Detail.Should().Contain("only security recorded with the ticker").And.Contain("BOND (ticker from 2026-03-02)");
        var input = result.EngineMetadata!.InputCoverage!.SecurityInputs!.Single();
        input.WindowOwnerId.Should().BeNull("nothing recorded says who held the ticker then");
        input.LotUnit.Should().Be(SecurityLotUnitKind.FaceValue);
        var check = await PreflightAsync(master, "BOND");
        check.Details.Should().Contain("termsRecordedLaterSymbols", "BOND").And.NotContainKey("assumedShareSymbols");
        await FluentActions.Awaiting(() => RunAsync(master, "BOND", 1, strict: true)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*not recorded by 2020-08-31*");
        (await PreflightAsync(master, "BOND", strict: true)).Status.Should().Be(BacktestPreflightCheckStatusDto.Failed);
    }

    [Fact]
    public async Task ImportedSplit_IsApplied()
    {
        WriteBars("SPLT", 400m, splitOn: new DateOnly(2020, 8, 31), after: 100m);
        var master = new FakeSecurityMaster();
        var id = master.Add("SPLT");
        master.WithAction(id, CorporateActionEventTypes.StockSplit, new DateOnly(2020, 8, 31), splitRatio: 4m)
            .RecordedOn(id, Loaded, (Loaded, "Equity", new { }, null)).TickerDated(id, Loaded);

        (await RunAsync(master, "SPLT", 10)).Snapshots[^1].Positions["SPLT"].Quantity.Should().Be(40);
    }

    [Theory]
    [InlineData("Equity", true)]
    [InlineData("Bond", false)]
    public async Task TickerClaimedBySeveralImportedSecurities_IsNeverSharesWhenOneIsNotAShare(string other, bool runs)
    {
        WriteBars("DUAL", 98m);
        var master = new FakeSecurityMaster();
        var first = master.Add("DUAL");
        var second = master.AddClaimant("DUAL", other);
        master.RecordedOn(first, Loaded, (Loaded, "Equity", new { }, null)).TickerDated(first, Loaded)
            .RecordedOn(second, Loaded, (Loaded, other, new { }, null)).TickerDated(second, Loaded);

        var preflight = await PreflightAsync(master, "DUAL");
        if (!runs)
        {
            await FluentActions.Awaiting(() => RunAsync(master, "DUAL", 10)).Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*2 securities*Bond*not assumed to be shares*");
            preflight.Status.Should().Be(BacktestPreflightCheckStatusDto.Failed);
            return;
        }

        var result = await RunAsync(master, "DUAL", 10);
        result.EngineMetadata!.InputCoverage!.SecurityInputs!.Single().SecurityId.Should().BeNull();
        result.BiasDisclosure!.Items.Should().ContainSingle(item => item.Code == "security-owner-unknown")
            .Which.Detail.Should().Contain("DUAL").And.Contain("2 securities").And.Contain("plain shares");
        result.BiasDisclosure.Items.Where(item => item.Code == "security-master-missing").Should().BeEmpty("both are recorded");
        preflight.Status.Should().Be(BacktestPreflightCheckStatusDto.Passed);
        preflight.Details.Should().Contain("assumedShareSymbols", "DUAL");
    }

    [Theory]
    [InlineData("Equity", true)]
    [InlineData("Bond", false)]
    public async Task TickerTakenByARename_IsNotGivenToTheSecurityBeforeIt(string assetClass, bool runs)
    {
        // The security carried another ticker first, so the bars under this one were somebody else's.
        WriteBars("META", 98m);
        var master = new FakeSecurityMaster();
        var id = master.Add("META", assetClass);
        master.AddEarlierTicker(id, "FB", new DateOnly(2012, 5, 18));
        master.RecordedOn(id, Loaded, (new DateOnly(2012, 5, 18), assetClass, new { }, null)).TickerDated(id, new DateOnly(2022, 6, 9));

        if (!runs)
        {
            await FluentActions.Awaiting(() => RunAsync(master, "META", 1)).Should().ThrowAsync<InvalidOperationException>();
            return;
        }

        var result = await RunAsync(master, "META", 1);
        result.EngineMetadata!.InputCoverage!.SecurityInputs!.Single().SecurityId.Should().BeNull();
        result.BiasDisclosure!.Items.Should().ContainSingle(item => item.Code == "security-owner-unknown")
            .Which.Detail.Should().Contain("META");
    }

    [Fact]
    public async Task OwnerRecordedInTime_IsNotReportedAsRecordedLater_WhenTheTickerWasReusedAfterwards()
    {
        WriteBars("FB", 98m);
        var master = new FakeSecurityMaster();
        var owner = master.Add("FB", "Bond");
        master.TickerDated(owner, Issued, to: new DateOnly(2020, 8, 29));
        var later = master.AddClaimant("FB");
        master.TickerDated(later, new DateOnly(2025, 1, 1));

        var result = await RunAsync(master, "FB", 10_000, strict: true);

        var input = result.EngineMetadata!.InputCoverage!.SecurityInputs!.Single();
        input.SecurityId.Should().Be(owner);
        input.TermsRecordedLater.Should().BeNull("its terms were recorded before the run's last day");
        result.BiasDisclosure!.Items.Should().NotContain(item => item.Code == "security-terms-recorded-later");
        var check = await PreflightAsync(master, "FB", strict: true);
        check.Status.Should().Be(BacktestPreflightCheckStatusDto.Passed);
        check.Details.Should().BeNull();
    }

    [Fact]
    public async Task KnownOwnerWithoutAnyTerms_IsRefused_NotAssumedToBeShares()
    {
        WriteBars("LATE", 98m);
        var master = new FakeSecurityMaster();
        master.RecordedOn(master.Add("LATE", "Bond"), Loaded);

        await FluentActions.Awaiting(() => RunAsync(master, "LATE", 1)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*LATE belongs to security*no terms*not assumed to be shares*");
        var check = await PreflightAsync(master, "LATE");
        check.Status.Should().Be(BacktestPreflightCheckStatusDto.Failed);
        check.Message.Should().Contain("not assumed to be shares").And.NotContain("()").And.NotContain("effective date");
    }

    [Theory]
    [InlineData("2020-08-29", "2020-08-29", "08-29")]
    [InlineData("2020-08-30", null, null)]
    public async Task Warmup_StartsWithTheTickersCurrentOwner(string takenOver, string? firstSeen, string? disclosedSession)
    {
        // $10 as company A, then $70 as company B; the warm-up used to join both into one series.
        var change = DateOnly.Parse(takenOver, System.Globalization.CultureInfo.InvariantCulture);
        WriteBars("TWIN", 10m, splitOn: change, after: 70m);
        var master = new FakeSecurityMaster { ReportsOwners = true };
        master.Add("TWIN");
        master.Reassign("TWIN", change);
        var strategy = new RecordBars();

        var result = await Engine(master).RunAsync(new BacktestRequest(new DateOnly(2020, 8, 30), To, ["TWIN"], DataRoot: _root) { WarmupFrom = From }, strategy);

        strategy.Closes.Should().OnlyContain(close => close == 70m, "no bar of the earlier company may reach the strategy");
        strategy.WarmupDates.FirstOrDefault().Should().Be(firstSeen is null ? default : DateOnly.Parse(firstSeen, System.Globalization.CultureInfo.InvariantCulture));
        var warmup = result.BiasDisclosure!.Items.Single(item => item.Code == "warm-up");
        warmup.Severity.Should().Be(BiasSeverity.Caution);
        warmup.Detail.Should().Contain($"TWIN named another security before {takenOver}").And.Contain(disclosedSession ?? "started cold");
    }

    [Fact]
    public async Task StrictRun_RefusesTermsRecordedLater_AndPreflightAgrees()
    {
        WriteBars("BOND", 98m);
        var master = new FakeSecurityMaster();
        master.RecordedOn(master.Add("BOND", "Bond"), Loaded, (Issued, "Bond", new { }, null));

        await FluentActions.Awaiting(() => RunAsync(master, "BOND", 1, strict: true)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*not recorded by 2020-08-31*");
        (await PreflightAsync(master, "BOND", strict: true)).Status.Should().Be(BacktestPreflightCheckStatusDto.Failed);
        var relaxed = await PreflightAsync(master, "BOND");
        relaxed.Status.Should().Be(BacktestPreflightCheckStatusDto.Passed);
        relaxed.Details.Should().Contain("termsRecordedLaterSymbols", "BOND");
        relaxed.Message.Should().NotContain("missing from the Security Master");
    }

    [Fact]
    public async Task UnknownSymbol_StillReplaysAsShares()
    {
        WriteBars("GHOST", 98m);
        var result = await RunAsync(new FakeSecurityMaster { ReportsOwners = true }, "GHOST", 10);

        result.BiasDisclosure!.SymbolsMissingFromSecurityMaster.Should().Equal("GHOST");
        result.BiasDisclosure.Items.Should().NotContain(item => item.Code == "security-terms-recorded-later");
    }

    [Theory]
    [InlineData(2010, true)]
    [InlineData(2022, false)]
    public async Task WithoutADatedReader_TodaysDefinitionIsUsedOnlyWhenItAlreadyApplied(int effectiveFrom, bool runs)
    {
        WriteBars("BOND", 98m);
        var identity = new CurrentOnlyIdentity(new DateTimeOffset(effectiveFrom, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var applied = await SecurityReplayTerms.ReadAsync(identity, identity.Id, AppliedOn.StartOf(To), KnownOn.Now(), default, identity.Master);

        applied.Should().HaveCount(runs ? 1 : 0);
        if (runs)
            applied[0].Should().Match<SecurityAppliedTerms>(terms => terms.Basis == SecurityAppliedTermsBasis.CurrentDefinition && terms.RecordedAt == null);
    }

    [Fact]
    public async Task PreflightRefusesATickerWithTwoOwnersInTheWindow_AsTheEngineDoes()
    {
        WriteBars("SWAP", 50m);
        var master = new FakeSecurityMaster { ReportsOwners = true };
        master.Add("SWAP");
        master.Reassign("SWAP", new DateOnly(2020, 8, 29));

        await FluentActions.Awaiting(() => RunAsync(master, "SWAP", 1)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*multiple*owners*");
        (await PreflightAsync(master, "SWAP")).Status.Should().Be(BacktestPreflightCheckStatusDto.Failed);
    }

    [Fact]
    public async Task SessionSchedule_UsesTheListingOfASecurityLoadedLater()
    {
        var master = new FakeSecurityMaster();
        var id = master.Add("LIST", listing: "LIST:XNYS");
        master.RecordedOn(id, Loaded, (Issued, "Equity", new { }, null));

        (await new HistoricalSessionScheduleResolver(master).ResolveAsync("LIST", From, To)).Should().NotBeNull();
        (await new HistoricalSessionScheduleResolver(new FakeSecurityMaster { ReportsOwners = true }).ResolveAsync("LIST", From, To)).Should().BeNull();
    }

    [Fact]
    public void EvidenceAndRequest_KeepTheirSerializedForm_WhenTheFallbackIsNotUsed()
    {
        var row = new ReplaySecurityInput("AAPL", Utc(From), Utc(To), Utc(To), ReplayIdentityLookup.WindowChecked, Guid.Empty, true,
            Guid.Empty, 3, SecurityStatusDto.Active, SecurityLotUnitKind.Shares, 1m, ReplayTickLookup.History, []);
        JsonSerializer.Serialize(row).Should().NotContain("RecordedLater");
        JsonSerializer.Serialize(new BacktestRequest(From, To)).Should().NotContain("RequireTermsRecordedByEnd");

        var coverage = new BacktestInputCoverage(1m, [], []) { SecurityInputs = [row] };
        // Recorded before this evidence existed; a retained run must keep recomputing it.
        coverage.SecurityInputsHash.Should().Be(HashBeforeThisField);
        (coverage with
        {
            SecurityInputs = [row with { TermsRecordedLater = new(SecurityAppliedTermsBasis.ValidTime, Utc(Issued), Utc(Loaded)) }]
        }).SecurityInputsHash.Should().NotBe(HashBeforeThisField);
    }

    private const string HashBeforeThisField = "b549195f4a4a56edb4db206f7d6e53a6d0219ae8b4680fc823d70cece53c1b49";

    [Fact]
    public async Task StrategyBuilder_DescribesASecurityLoadedLater()
    {
        var master = new FakeSecurityMaster();
        var id = master.Add("BOND", "Bond");
        master.RecordedOn(id, Loaded, (Issued, "Bond", new { }, 0.125m));
        var definition = new Meridian.Backtesting.Sdk.Strategies.Composed.StrategyDefinition { Name = "n", Instruments = [new() { Alias = "B", Symbol = "BOND" }] };

        var result = await new StrategyBuilderReferenceService(master).ResolveAsync(definition, To);

        var card = result.Instruments.Single();
        card.SecurityId.Should().Be(id);
        card.ReferenceConstants["tick_size"].Should().Be(0.125);
        result.Diagnostics.Should().Contain(row => row.Message.Contains("recorded in the Security Master after 2020-08-31"));
    }

    [Fact]
    public async Task StrategyBuilder_DescribesAnImportedSecurity_AndRefusesATickerSeveralClaim()
    {
        var master = new FakeSecurityMaster();
        var id = master.Add("BOND", "Bond");
        master.RecordedOn(id, Loaded, (Loaded, "Bond", new { }, 0.125m)).TickerDated(id, Loaded);
        var definition = new Meridian.Backtesting.Sdk.Strategies.Composed.StrategyDefinition { Name = "n", Instruments = [new() { Alias = "B", Symbol = "BOND" }] };

        var alone = await new StrategyBuilderReferenceService(master).ResolveAsync(definition, To);

        alone.Instruments.Single().AssetClass.Should().Be("Bond");
        alone.Diagnostics.Should().Contain(row => row.Message.Contains("earliest recorded definition"));

        var other = master.AddClaimant("BOND");
        master.RecordedOn(other, Loaded, (Loaded, "Equity", new { }, null)).TickerDated(other, Loaded);
        (await new StrategyBuilderReferenceService(master).ResolveAsync(definition, To)).Diagnostics
            .Should().Contain(row => row.Severity == Meridian.Backtesting.Sdk.Strategies.Composed.StrategyDiagnosticSeverity.Error && row.Message.Contains("not assumed to be shares"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Discovery_RefusesFiguresThatSpanAReusedTicker(bool reportsOwners)
    {
        // $10 as company A, $100 as company B: a +900% "return" nobody could earn.
        WriteBars("TWIN", 10m, splitOn: new DateOnly(2020, 8, 30), after: 100m, to: new DateOnly(2020, 9, 3));
        WriteBars("SOLO", 20m, to: new DateOnly(2020, 9, 3));
        var master = new FakeSecurityMaster { ReportsOwners = reportsOwners };
        master.Add("SOLO");
        master.Add("TWIN");
        master.Reassign("TWIN", new DateOnly(2020, 8, 30));
        var discovery = new StrategyBuilderDiscoveryService(_root, new StrategyBuilderReferenceService(master));
        StrategyBuilderDiscoveryRequest Request(int window) => new()
        {
            Symbols = ["TWIN", "SOLO"],
            AsOf = new DateOnly(2020, 9, 3),
            PriceBasis = StrategyBuilderDiscoveryPriceBasis.AsTraded,
            Ranking = [new(StrategyBuilderDiscoveryMetric.TotalReturn, Window: window)]
        };

        var spanning = await discovery.ScreenAsync(Request(6));
        spanning.Error.Should().BeNull();
        var metric = spanning.Rows!.Single(row => row.Symbol == "TWIN").Metrics.Single();
        metric.Value.Should().BeNull();
        metric.Unavailable.Should().Contain("more than one security between 2020-08-28 and 2020-09-03");
        spanning.Rows!.Single(row => row.Symbol == "SOLO").Metrics.Single().Value.Should().Be(0d);

        var after = await discovery.ScreenAsync(Request(3));
        after.Rows!.Single(row => row.Symbol == "TWIN").Metrics.Single().Value.Should().Be(0d, "the last four bars are all company B's");

        var compared = await discovery.CompareAsync(new(["TWIN", "SOLO"], new DateOnly(2020, 9, 3), Window: 6));
        compared.Series!.Single(row => row.Symbol == "TWIN").Error.Should().Contain("more than one security");
    }

    [Fact]
    public async Task Discovery_CountsARetiredOwnerOnlyWhileItExisted()
    {
        // The first company was delisted years ago and its ticker was never ended; the second uses it now.
        WriteBars("ABC", 20m, to: new DateOnly(2020, 9, 3));
        var master = new FakeSecurityMaster();
        master.Add("ABC", status: SecurityStatusDto.Inactive, endedAt: new DateOnly(2015, 6, 1));
        master.TickerDated(master.AddClaimant("ABC"), new DateOnly(2018, 1, 1));
        var discovery = new StrategyBuilderDiscoveryService(_root, new StrategyBuilderReferenceService(master));

        var compared = await discovery.CompareAsync(new(["ABC"], new DateOnly(2020, 9, 3), Window: 6));
        var screened = await discovery.ScreenAsync(new()
        {
            Symbols = ["ABC"],
            AsOf = new DateOnly(2020, 9, 3),
            PriceBasis = StrategyBuilderDiscoveryPriceBasis.AsTraded,
            Ranking = [new(StrategyBuilderDiscoveryMetric.TotalReturn, Window: 6)]
        });

        screened.Rows!.Single().Metrics.Single().Value.Should().Be(0d, "every bar is the second company's");
        (compared.Series?.SingleOrDefault()?.Error ?? compared.Error ?? "").Should().NotContain("more than one security");
    }

    private BacktestEngine Engine(FakeSecurityMaster master) =>
        new(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_root, new StorageOptions()), master);

    private Task<BacktestResult> RunAsync(FakeSecurityMaster master, string symbol, long quantity, bool strict = false) =>
        Engine(master).RunAsync(new BacktestRequest(From, To, [symbol], InitialCash: 2_000_000m, DataRoot: _root, CommissionKind: BacktestCommissionKind.Free)
        {
            RequireTermsRecordedByEnd = strict
        }, new BuyOnce(symbol, quantity));

    private async Task<BacktestPreflightCheckResultDto> PreflightAsync(FakeSecurityMaster master, string symbol, bool strict = false) =>
        (await new BacktestPreflightService(instrumentSupport: new BacktestInstrumentSupportService(master, master))
            .RunAsync(new BacktestPreflightRequestDto(From, To, _root, [symbol]) { RequireTermsRecordedByEnd = strict }))
            .Checks.Single(check => check.Name == "Instrument Support");

    private static DateTimeOffset Utc(DateOnly date) => new(date, TimeOnly.MinValue, TimeSpan.Zero);

    private void WriteBars(string symbol, decimal price, DateOnly? splitOn = null, decimal after = 0m, DateOnly? to = null)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, symbol)).FullName;
        using var writer = new StreamWriter(Path.Combine(directory, $"{symbol}_bars_{From:yyyy-MM-dd}.jsonl"));
        var sequence = 1L;
        for (var date = From; date <= (to ?? To); date = date.AddDays(1))
        {
            if (date == splitOn)
                price = after;
            var bar = new HistoricalBar(symbol, date, price, price, price, price, 100_000_000L, "test", sequence++, PriceBasis: HistoricalPriceBasis.Raw);
            writer.WriteLine(JsonSerializer.Serialize(MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "test", sequence), MarketDataJsonContext.HighPerformanceOptions));
        }
    }

    private sealed class CurrentOnlyIdentity(DateTimeOffset effectiveFrom) : ISecurityIdentityQueryService
    {
        private readonly FakeCurrent _master = new(effectiveFrom);
        public Guid Id => _master.Id;
        public ISecurityMasterQueryService Master => _master;
        public Task<SecurityDetailDto?> GetByIdentifierAsync(SecurityIdentifierKind identifierKind, string identifierValue, string? provider,
            CancellationToken ct = default, DateTimeOffset? asOfUtc = null) => Task.FromResult<SecurityDetailDto?>(null);
    }

    /// <summary>Knows only today's definition: every historical member is unavailable.</summary>
    private sealed class FakeCurrent(DateTimeOffset effectiveFrom) : ISecurityMasterQueryService
    {
        public Guid Id { get; } = Guid.NewGuid();
        public Task<SecurityDetailDto?> GetByIdAsync(Guid securityId, CancellationToken ct = default) => Task.FromResult<SecurityDetailDto?>(
            new(Id, "Bond", SecurityStatusDto.Active, "Bond", "USD", default, default, [], [], 4, effectiveFrom, null));
        public Task<SecurityDetailDto?> GetByIdAsOfAsync(Guid securityId, DateTimeOffset asOfUtc, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SecurityDetailDto?> GetByIdentifierAsync(SecurityIdentifierKind identifierKind, string identifierValue, string? provider, CancellationToken ct = default, DateTimeOffset? asOfUtc = null) => throw new NotSupportedException();
        public Task<IReadOnlyList<SecuritySummaryDto>> SearchAsync(SecuritySearchRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<SecurityMasterEventEnvelope>> GetHistoryAsync(SecurityHistoryRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SecurityEconomicDefinitionRecord?> GetEconomicDefinitionByIdAsync(Guid securityId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PreferredEquityTermsDto?> GetPreferredEquityTermsAsync(Guid securityId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ConvertibleEquityTermsDto?> GetConvertibleEquityTermsAsync(Guid securityId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TradingParametersDto?> GetTradingParametersAsync(Guid securityId, DateTimeOffset asOf, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<CorporateActionDto>> GetCorporateActionsAsync(Guid securityId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class RecordBars : IBacktestStrategy
    {
        public List<decimal> Closes { get; } = [];
        public List<DateOnly> WarmupDates { get; } = [];
        public string Name => "RecordBars";
        public void Initialize(IBacktestContext ctx) { }
        public void OnTrade(Trade trade, IBacktestContext ctx) { }
        public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
        public void OnBar(HistoricalBar bar, IBacktestContext ctx)
        {
            Closes.Add(bar.Close);
            if (ctx.IsWarmingUp)
                WarmupDates.Add(bar.SessionDate);
        }
        public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
        public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
        public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
        public void OnFinished(IBacktestContext ctx) { }
    }

    private sealed class BuyOnce(string symbol, long quantity) : IBacktestStrategy
    {
        private bool _bought;
        public string Name => "BuyOnce";
        public void Initialize(IBacktestContext ctx) { }
        public void OnTrade(Trade trade, IBacktestContext ctx) { }
        public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
        public void OnBar(HistoricalBar bar, IBacktestContext ctx)
        {
            if (_bought)
                return;
            _bought = true;
            ctx.PlaceMarketOrder(symbol, quantity);
        }
        public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
        public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
        public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
        public void OnFinished(IBacktestContext ctx) { }
    }
}
