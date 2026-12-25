using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Backtesting;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Backtesting;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Instruments.FixedIncome;
using Meridian.Ledger;
using Meridian.Storage;
using Meridian.Storage.SecurityMaster;
using Meridian.Storage.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using IContractsQuery = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Reads for a date before a security was loaded, against real events: replays on both sides of the
/// load, bond pages on a past date, and the securities that existed then.
/// </summary>
[Trait("Category", "Integration")]
public sealed partial class SecurityTermsAppliedThenPostgresTests : IClassFixture<SecurityMasterDatabaseFixture>, IDisposable
{
    private static readonly DateTimeOffset Listed = new(2010, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly BeforeLoad = new(2020, 8, 27);
    private static readonly DateOnly AfterLoad = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
    private readonly PostgresSecurityMasterEventStore _events;
    private readonly PostgresSecurityMasterStore _store;
    private readonly SecurityMasterService _writer;
    private readonly SecurityMasterQueryService _query;
    private readonly PostgresBondReferenceProjectionStore _bonds;
    private readonly SecurityMasterOptions _fixtureOptions;
    private readonly string _tag = Guid.NewGuid().ToString("N")[..5].ToUpperInvariant();
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-applied-then-").FullName;

    public SecurityTermsAppliedThenPostgresTests(SecurityMasterDatabaseFixture fixture)
    {
        _fixtureOptions = fixture.Options;
        _events = new(fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        _store = new(fixture.Options);
        _bonds = new(fixture.Options);
        var snapshots = new PostgresSecurityMasterSnapshotStore(fixture.Options);
        var rebuilder = new SecurityMasterAggregateRebuilder(_events, snapshots);
        _writer = new(_events, snapshots, _store, rebuilder, fixture.Options, NullLogger<SecurityMasterService>.Instance);
        _query = new(_events, _store, rebuilder);
    }

    public void Dispose()
    {
        _writer.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [SecurityMasterDatabaseFact]
    public async Task BondAndFund_ReplayTheSameOnBothSidesOfTheLoadDate()
    {
        var bond = "B" + _tag;
        var fund = "F" + _tag;
        await CreateAsync("Bond", bond, BondTerms("2040-06-15", 5m));
        await CreateAsync("InvestmentFund", fund, new { });

        foreach (var (symbol, spent, unit) in new[] { (bond, 9_800m, SecurityLotUnitKind.FaceValue), (fund, 980_000m, SecurityLotUnitKind.Units) })
        {
            var (before, after) = (await RunAsync(symbol, BeforeLoad, 98m), await RunAsync(symbol, AfterLoad, 98m));
            foreach (var result in new[] { before, after })
            {
                (2_000_000m - result.Snapshots[^1].Cash).Should().Be(spent);
                Input(result).LotUnit.Should().Be(unit);
            }

            Input(before).TermsRecordedLater!.AppliesFrom.Should().Be(Listed);
            Input(after).TermsRecordedLater.Should().BeNull();
            before.BiasDisclosure!.Items.Should().Contain(item => item.Code == "security-terms-recorded-later");
            after.BiasDisclosure!.Items.Should().NotContain(item => item.Code == "security-terms-recorded-later");
        }
    }

    [SecurityMasterDatabaseFact]
    public async Task Split_IsAppliedOnBothSidesOfTheLoadDate_IncludingAReplayThatSpansIt()
    {
        var starts = new[] { BeforeLoad, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1), AfterLoad };
        for (var i = 0; i < starts.Length; i++)
        {
            var symbol = $"S{i}{_tag}";
            var id = await CreateAsync("Equity", symbol, new { });
            await _events.AppendCorporateActionAsync(new CorporateActionDto(Guid.NewGuid(), id, CorporateActionEventTypes.StockSplit, starts[i].AddDays(2),
                null, null, null, 4m, null, null, null, null, null, null));

            var result = await RunAsync(symbol, starts[i], 400m, quantity: 10, splitTo: 100m);

            result.Snapshots[^1].Positions[symbol].Quantity.Should().Be(40, "the split is stored, whenever it was loaded");
            result.BiasDisclosure!.SymbolsMissingFromSecurityMaster.Should().BeEmpty();
        }
    }

    [SecurityMasterDatabaseFact]
    public async Task Future_IsRefused_AndTheRegisteredPreflightAgrees()
    {
        var symbol = "U" + _tag;
        await CreateAsync("Future", symbol, new { rootSymbol = "ES", contractMonth = "2020-09", expiry = "2020-09-18", multiplier = 50m });

        await FluentActions.Awaiting(() => RunAsync(symbol, BeforeLoad, 3_500m, quantity: 1)).Should().ThrowAsync<NotSupportedException>();

        await using var host = Host();
        var report = await host.GetRequiredService<Meridian.Contracts.Services.IBacktestPreflightService>()
            .RunAsync(new BacktestPreflightRequestDto(BeforeLoad, BeforeLoad.AddDays(2), _root, [symbol]));
        report.Checks.Single(check => check.Name == "Instrument Support").Status.Should().Be(BacktestPreflightCheckStatusDto.Failed);
    }

    [SecurityMasterDatabaseFact]
    public async Task TermsChangedLater_UseTheVersionValidOnTheReplayDate_ThroughTheRegisteredEngine()
    {
        var symbol = "T" + _tag;
        var id = await CreateAsync("Equity", symbol, new { }, tick: 0.05m);
        await _writer.AmendTermsAsync(new(id, 1, Common(symbol, 0.01m), null, [], [], new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            "test", "steward", null, "tick size cut"));
        WriteBars(symbol, BeforeLoad, 100.13m, null);

        await using var host = Host();
        var request = Request(symbol, BeforeLoad);
        var result = await host.GetRequiredService<Func<BacktestRequest, BacktestEngine>>()(request).RunAsync(request, new BuyOnce(symbol, 10));

        Input(result).StreamVersion.Should().Be(1, "the 2024 change does not reach a 2020 replay");
        Input(result).TickChanges.Should().ContainSingle().Which.TickSize.Should().Be(0.05m);

        await FluentActions.Awaiting(() => host.GetRequiredService<Func<BacktestRequest, BacktestEngine>>()(request)
                .RunAsync(request with { RequireTermsRecordedByEnd = true }, new BuyOnce(symbol, 10)))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*preflight failed*not recorded by*");
    }

    [SecurityMasterDatabaseFact]
    public async Task BondPageOnAPastDate_ShowsTheTermsThatApplied_AndDropsBondsThatDidNotMatch()
    {
        var recut = await CreateAsync("Bond", "R" + _tag, BondTerms("2040-06-15", 5m));
        await AmendBondAsync(recut, BondTerms("2040-06-15", 7m));
        var extended = await CreateAsync("Bond", "X" + _tag, BondTerms("2030-06-15", 5m));
        await AmendBondAsync(extended, BondTerms("2040-06-15", 5m));
        var unborn = await CreateAsync("Bond", "N" + _tag, BondTerms("2040-06-15", 5m), new DateTimeOffset(2023, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var service = new BondProjectionService(_store, _bonds, appliedTerms: _query);
        var (from, to) = (new DateOnly(2040, 1, 1), new DateOnly(2040, 12, 31));

        var then = await service.GetMaturityLadderPageAsync(from, to, 500, asOf: new DateOnly(2022, 6, 1));
        var now = await service.GetMaturityLadderPageAsync(from, to, 500);

        then.TermsAppliedOn.Should().Be(new DateOnly(2022, 6, 1));
        then.Items.Single(row => row.SecurityId == recut).AccrualConvention!.FixedCouponRate.Should().Be(5m);
        then.Items.Select(row => row.SecurityId).Should().NotContain([extended, unborn]);
        then.ExcludedByDate!.Single(row => row.SecurityId == extended).Should().Match<Meridian.Contracts.FixedIncome.BondReferenceExclusion>(row => row.HadTerms && row.Reason.Contains("2030-06-15"));
        then.ExcludedByDate!.Single(row => row.SecurityId == unborn).HadTerms.Should().BeFalse();
        now.TermsAppliedOn.Should().BeNull();
        now.Items.Single(row => row.SecurityId == recut).AccrualConvention!.FixedCouponRate.Should().Be(7m);
        now.Items.Select(row => row.SecurityId).Should().Contain([extended, unborn]);

        // Unchanged terms must read exactly as the stored projection does.
        var steady = await CreateAsync("Bond", "Y" + _tag, BondTerms("2040-06-15", 5m));
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        var dated = (await service.GetMaturityLadderPageAsync(from, to, 500, asOf: yesterday)).Items.Single(row => row.SecurityId == steady);
        dated.Should().BeEquivalentTo((await service.GetMaturityLadderPageAsync(from, to, 500)).Items.Single(row => row.SecurityId == steady),
            options => options.ComparingByMembers<JsonElement>().Excluding(ctx => ctx.Type == typeof(JsonElement)));
    }

    [SecurityMasterDatabaseFact]
    public async Task AppliedTerms_CarryTheRecordedVersion_AcrossAStatusChange()
    {
        var id = await CreateAsync("Bond", "V" + _tag, BondTerms("2040-06-15", 5m));
        await _writer.DeactivateAsync(new(id, 1, new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero), "test", "steward", null, "called"));

        var applied = (await _query.GetAppliedTermsAsync(id, AppliedOn.StartOf(new DateOnly(2022, 1, 1)), KnownOn.Now())).Should().ContainSingle().Which;

        applied.Security.Version.Should().Be(1);
        applied.Security.Status.Should().Be(SecurityStatusDto.Active);
        applied.RecordedVersion.Should().Be(2, "the newest version repeats these terms, and bond pricing pins the newest");
    }

    [SecurityMasterDatabaseFact]
    public async Task Universe_ListsADelistedNameForTheDatesItExisted_AndCountsWhyOthersAreOut()
    {
        var beforeLoad = DateTimeOffset.UtcNow.AddMinutes(-5);
        var delisted = await CreateAsync("Equity", "D" + _tag, new { });
        var knownBeforeDelisting = DateTimeOffset.UtcNow;
        await Task.Delay(20);
        await _writer.DeactivateAsync(new(delisted, 1, new DateTimeOffset(2021, 3, 1, 0, 0, 0, TimeSpan.Zero), "test", "steward", null, "bankrupt"));
        var survivor = await CreateAsync("Equity", "E" + _tag, new { });
        var later = await CreateAsync("Equity", "L" + _tag, new { }, new DateTimeOffset(2022, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var bond = await CreateAsync("Bond", "Q" + _tag, BondTerms("2040-06-15", 5m));

        var then = await UniverseAsync(new DateOnly(2020, 6, 1), KnownOn.Now(), "Equity");
        var now = await UniverseAsync(new DateOnly(2023, 6, 1), KnownOn.Now(), "equity");
        var knownEarlier = await UniverseAsync(new DateOnly(2023, 6, 1), new(knownBeforeDelisting), "Equity");
        var unloaded = await UniverseAsync(new DateOnly(2020, 6, 1), new(beforeLoad), null);

        then.Ids.Should().Contain([delisted, survivor]).And.NotContain([later, bond]);
        now.Ids.Should().Contain([survivor, later]).And.NotContain(delisted);
        knownEarlier.Ids.Should().Contain(delisted, "nobody had recorded the delisting yet").And.NotContain(survivor);
        unloaded.Ids.Should().NotContain([delisted, survivor, later, bond]);
        then.Last.Excluded.Should().Contain(row => row.Reason == SecurityUniverseExclusionReason.NotYetActive && row.Securities >= 1)
            .And.Contain(row => row.Reason == SecurityUniverseExclusionReason.OtherAssetClass && row.Securities >= 1);
        now.Last.Excluded.Should().Contain(row => row.Reason == SecurityUniverseExclusionReason.AlreadyEnded);
        then.Last.TotalActive.Should().Be(then.Ids.Count, "every page counts the whole universe, and paging loses nothing");
        then.Last.Limitations.Should().Contain(text => text.Contains("never loaded is absent"));
        await FluentActions.Awaiting(() => _query.ReadUniverseAsync(new(AppliedOn.StartOf(BeforeLoad), KnownOn.Now(), Take: 501)))
            .Should().ThrowAsync<ArgumentException>();
    }

    private async Task<(IReadOnlyList<Guid> Ids, SecurityUniversePage Last)> UniverseAsync(DateOnly on, KnownOn known, string? assetClass)
    {
        var ids = new List<Guid>();
        SecurityUniversePage page;
        Guid? after = null;
        do
        {
            page = await _query.ReadUniverseAsync(new(AppliedOn.StartOf(on), known, assetClass, after, Take: 2));
            page.Members.Should().HaveCountLessThanOrEqualTo(2);
            ids.AddRange(page.Members.Select(member => member.SecurityId));
            after = page.NextAfter;
        } while (after is not null);
        ids.Should().OnlyHaveUniqueItems();
        return (ids, page);
    }

    private ServiceProvider Host()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IContractsQuery>(_query);
        services.AddSecurityMasterContractAdapters();
        services.AddMeridianBacktesting();
        return services.BuildServiceProvider();
    }

    private async Task<Guid> CreateAsync(string assetClass, string ticker, object terms, DateTimeOffset? from = null, decimal? tick = null)
    {
        var id = Guid.NewGuid();
        var start = from ?? Listed;
        await _writer.CreateAsync(new CreateSecurityRequest(id, assetClass, Common(ticker, tick), JsonSerializer.SerializeToElement(terms),
            [new(SecurityIdentifierKind.Ticker, ticker, true, start)], start, "test", "steward", null, null));
        return id;
    }

    private Task AmendBondAsync(Guid id, object terms) => _writer.AmendTermsAsync(new(id, 1, null, JsonSerializer.SerializeToElement(terms), [], [],
        new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero), "test", "steward", null, "amended in 2024"));

    private static JsonElement Common(string name, decimal? tick) => tick is { } size
        ? JsonSerializer.SerializeToElement(new { displayName = name, currency = "USD", tickSize = size })
        : JsonSerializer.SerializeToElement(new { displayName = name, currency = "USD" });

    private static object BondTerms(string maturity, decimal coupon) => new
    {
        maturity,
        issueDate = "2010-01-01",
        par = 1000m,
        couponType = "Fixed",
        couponRate = coupon,
        paymentFrequency = "SemiAnnual",
        dayCount = "30/360"
    };

    private static ReplaySecurityInput Input(BacktestResult result) => result.EngineMetadata!.InputCoverage!.SecurityInputs!.Single();

    private BacktestRequest Request(string symbol, DateOnly from) => new(from, from.AddDays(2), [symbol], InitialCash: 2_000_000m,
        DataRoot: _root, CommissionKind: BacktestCommissionKind.Free, SlippageBasisPoints: 0m);

    private async Task<BacktestResult> RunAsync(string symbol, DateOnly from, decimal price, long quantity = 10_000, decimal? splitTo = null, bool strict = false)
    {
        WriteBars(symbol, from, price, splitTo);
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_root, new StorageOptions()), (IContractsQuery)_query);
        return await engine.RunAsync(Request(symbol, from) with { RequireTermsRecordedByEnd = strict }, new BuyOnce(symbol, quantity));
    }

    private void WriteBars(string symbol, DateOnly from, decimal price, decimal? splitTo)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, symbol)).FullName;
        using var writer = new StreamWriter(Path.Combine(directory, $"{symbol}_bars_{from:yyyy-MM-dd}.jsonl"));
        for (var day = 0; day <= 2; day++)
        {
            var close = day == 2 ? splitTo ?? price : price;
            var bar = new HistoricalBar(symbol, from.AddDays(day), close, close, close, close, 100_000_000L, "test", day + 1, PriceBasis: HistoricalPriceBasis.Raw);
            writer.WriteLine(JsonSerializer.Serialize(MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "test", day + 1), MarketDataJsonContext.HighPerformanceOptions));
        }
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
