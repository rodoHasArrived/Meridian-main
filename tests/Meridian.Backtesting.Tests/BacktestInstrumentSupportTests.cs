using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Backtesting;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// What Meridian says it can backtest must be what the engine runs. These tests compare every
/// support claim with the engine's own refusal, so adding an asset class or a pricing model cannot
/// leave preflight, the Strategy Builder or the support reports describing something else.
/// </summary>
public sealed class BacktestInstrumentSupportTests
{
    private static readonly DateTimeOffset AsOf = new(2024, 6, 3, 0, 0, 0, TimeSpan.Zero);

    public static TheoryData<string> AssetClasses => [.. SecurityAssetClassCatalog.AssetClasses];

    [Theory]
    [MemberData(nameof(AssetClasses))]
    public void NativeClaim_MatchesWhatTheEngineAccepts(string assetClass)
    {
        foreach (var multiplier in new decimal?[] { null, 1m, 50m })
        {
            var terms = Terms(assetClass, multiplier);
            var claim = BacktestInstrumentSupport.ForSecurity(assetClass, terms, "USD", isActive: true).For(BacktestPaths.NativeReplay);

            var engine = Record.Exception(() => BacktestEngine.ResolveLotConventions(
                new Dictionary<string, SecurityDetailDto> { ["X"] = Security(assetClass, terms) }));

            (claim.State == BacktestSupportState.Unsupported).Should().Be(engine is not null,
                $"{assetClass} with multiplier {multiplier} is claimed {claim.State} and the engine said: {engine?.Message ?? "accepted"}");
            claim.State.Should().NotBe(BacktestSupportState.DependsOnTerms, "a security's own terms settle it");
            claim.Reason.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Theory]
    [MemberData(nameof(AssetClasses))]
    public void ClassClaim_IsNeverStrongerThanTheSecuritysOwn(string assetClass)
    {
        var claimed = BacktestInstrumentSupport.ForAssetClass(assetClass).For(BacktestPaths.NativeReplay).State;
        var one = NativeState(assetClass, 1m);
        var fifty = NativeState(assetClass, 50m);

        if (claimed == BacktestSupportState.DependsOnTerms)
        {
            one.Should().NotBe(BacktestSupportState.Unsupported);
            fifty.Should().Be(BacktestSupportState.Unsupported);
        }
        else
        {
            one.Should().Be(claimed);
            fifty.Should().Be(claimed);
        }
    }

    [Fact]
    public void KnownClasses_AreDescribedByWhatLimitsThem()
    {
        NativeState("Equity", null).Should().Be(BacktestSupportState.Supported);
        BacktestInstrumentSupport.ForAssetClass("Commodity").For(BacktestPaths.NativeReplay).State.Should().Be(BacktestSupportState.DependsOnTerms);

        var bond = BacktestInstrumentSupport.ForAssetClass("Bond");
        bond.For(BacktestPaths.NativeReplay).State.Should().Be(BacktestSupportState.SupportedWithLimits);
        bond.For(BacktestPaths.NativeReplay).Reason.Should().Contain("percentage of par").And.Contain("Accrued interest is not modelled");
        bond.For(BacktestPaths.StrategyDefinition).State.Should().Be(BacktestSupportState.Unsupported,
            "a definition divides money by the quote, which is a hundred times wrong for a percent-of-par price");

        BacktestInstrumentSupport.ForAssetClass("Option").Should().OnlyContain(path => path.State == BacktestSupportState.Unsupported);
        BacktestInstrumentSupport.ForAssetClass("NotAClass").Should().OnlyContain(path => path.State == BacktestSupportState.Unsupported);
    }

    [Theory]
    [InlineData("USD", true, true)]
    [InlineData("EUR", true, false)]
    [InlineData("USD", false, false)]
    public void Canonical_NeedsAnActiveUsdEquity(string currency, bool active, bool supported)
    {
        BacktestInstrumentSupport.ForSecurity("Equity", null, currency, active).For(BacktestPaths.CanonicalCorporateActions).State
            .Should().Be(supported ? BacktestSupportState.Supported : BacktestSupportState.Unsupported);
        BacktestInstrumentSupport.CanReplayCanonically("Equity", currency, active).Should().Be(supported);
    }

    [Theory]
    [InlineData("EUR", "It trades in EUR")]
    [InlineData("", "currency is not recorded")]
    public void ForeignOrUnknownCurrency_IsALimit_NotPlainSupport(string currency, string expected)
    {
        var paths = BacktestInstrumentSupport.ForSecurity("Equity", null, currency, isActive: true);

        foreach (var path in new[] { BacktestPaths.NativeReplay, BacktestPaths.StrategyDefinition })
        {
            paths.For(path).State.Should().Be(BacktestSupportState.SupportedWithLimits);
            paths.For(path).Reason.Should().Contain(expected);
        }
    }

    [Fact]
    public async Task Service_AssessesEachSymbolOnItsOwnTerms_AndNeverGuesses()
    {
        var master = new FakeSecurityMaster();
        var id = master.Add("AAPL");
        master.Add("ESZ6", assetClass: "Future");
        master.Add("GONE", status: SecurityStatusDto.Inactive);
        var service = new BacktestInstrumentSupportService(securityMaster: master);

        var report = await service.ReportAsync([" aapl ", "ESZ6", "GONE", "GHOST", "AAPL", ""], AsOf);

        report.Symbols.Select(row => row.Symbol).Should().Equal("AAPL", "ESZ6", "GONE", "GHOST");
        report.Symbols[0].SecurityId.Should().Be(id);
        report.Symbols[0].Paths.Should().OnlyContain(path => path.State == BacktestSupportState.Supported);
        report.Symbols[1].Paths.Should().OnlyContain(path => path.State == BacktestSupportState.Unsupported);
        report.Symbols[2].IsInactive.Should().BeTrue();
        report.Symbols[2].Paths.For(BacktestPaths.CanonicalCorporateActions).State.Should().Be(BacktestSupportState.Unsupported);
        report.Symbols[3].Resolution.Should().Be(BacktestSymbolResolution.NotFound);
        report.Symbols[3].Paths.For(BacktestPaths.NativeReplay).Reason.Should().Contain("assumes plain USD shares");
        report.AssetClasses.Select(row => row.AssetClass).Should().BeEquivalentTo(SecurityAssetClassCatalog.AssetClasses);
    }

    [Fact]
    public async Task Service_ReadsTheSecurityThatHeldTheTickerThen()
    {
        var master = new FakeSecurityMaster();
        master.Add("XYZ");
        master.Reassign("XYZ", new DateOnly(2024, 1, 1), assetClass: "Option");
        var service = new BacktestInstrumentSupportService(securityMaster: master);

        (await service.AssessAsync(["XYZ"], new DateTimeOffset(2023, 6, 1, 0, 0, 0, TimeSpan.Zero))).Single().AssetClass.Should().Be("Equity");
        (await service.AssessAsync(["XYZ"], AsOf)).Single().AssetClass.Should().Be("Option");
    }

    [Fact]
    public async Task Service_WithoutAReadableSecurityMaster_ReportsUnknown()
    {
        var services = new[]
        {
            new BacktestInstrumentSupportService(),
            new BacktestInstrumentSupportService(securityMaster: new FakeSecurityMaster { IsAvailable = false }),
            new BacktestInstrumentSupportService(new FailingIdentity(new IOException("offline")))
        };
        foreach (var service in services)
        {
            var row = (await service.AssessAsync(["AAPL"], AsOf)).Single();
            row.Resolution.Should().Be(BacktestSymbolResolution.Unavailable);
            row.Paths.Should().HaveCount(3).And.OnlyContain(path => path.State == BacktestSupportState.Unknown);
        }

        var cancelled = () => new BacktestInstrumentSupportService(new FailingIdentity(new OperationCanceledException())).AssessAsync(["AAPL"], AsOf);
        await cancelled.Should().ThrowAsync<OperationCanceledException>("cancellation is not a failed lookup");
    }

    [Fact]
    public async Task Preflight_NamesEveryUnpriceableSymbolAtOnce_BeforeTheEngineReadsData()
    {
        var root = Directory.CreateTempSubdirectory("meridian-support-");
        try
        {
            var master = new FakeSecurityMaster();
            master.Add("AAPL");
            master.Add("ESZ6", assetClass: "Future");
            master.Add("OPT", assetClass: "Option");
            var preflight = new BacktestPreflightService(instrumentSupport: new BacktestInstrumentSupportService(securityMaster: master));

            var check = (await preflight.RunAsync(new(new(2024, 1, 1), new(2024, 1, 31), root.FullName, ["AAPL", "ESZ6", "OPT", "GHOST"])))
                .Checks.Single(row => row.Name == "Instrument Support");

            check.Status.Should().Be(BacktestPreflightCheckStatusDto.Failed);
            check.Message.Should().Contain("'ESZ6' (Future)").And.Contain("'OPT' (Option)").And.NotContain("AAPL");
            check.Details!["unsupportedSymbols"].Should().Be("ESZ6,OPT");
            check.Details["assumedShareSymbols"].Should().Be("GHOST");

            var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
                new StorageCatalogService(root.FullName, new StorageOptions()), master, backtestPreflightService: preflight);
            var run = () => engine.RunAsync(
                new BacktestRequest(new(2024, 1, 1), new(2024, 1, 31), Symbols: ["ESZ6", "OPT"], DataRoot: root.FullName), new IdleStrategy());
            (await run.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("ESZ6").And.Contain("OPT");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Preflight_WarnsWhenItCouldNotCheck_AndStaysSilentWithoutASecurityMaster()
    {
        var root = Directory.CreateTempSubdirectory("meridian-support-");
        try
        {
            var request = new BacktestPreflightRequestDto(new(2024, 1, 1), new(2024, 1, 31), root.FullName, ["AAPL"]);

            var unread = await new BacktestPreflightService(
                instrumentSupport: new BacktestInstrumentSupportService(new FailingIdentity(new IOException("offline")))).RunAsync(request);
            var none = await new BacktestPreflightService(instrumentSupport: new BacktestInstrumentSupportService()).RunAsync(request);

            unread.IsReadyToRun.Should().BeTrue("an unreadable Security Master does not prove the symbol unpriceable");
            unread.Checks.Single(row => row.Name == "Instrument Support").Status.Should().Be(BacktestPreflightCheckStatusDto.Warning);
            none.Checks.Should().NotContain(row => row.Name == "Instrument Support");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static BacktestSupportState NativeState(string assetClass, decimal? multiplier) =>
        BacktestInstrumentSupport.ForSecurity(assetClass, Terms(assetClass, multiplier), "USD", isActive: true).For(BacktestPaths.NativeReplay).State;

    private static JsonElement Terms(string assetClass, decimal? multiplier)
    {
        var terms = new Dictionary<string, decimal>();
        if (multiplier is { } value && SecurityAssetClassCatalog.GetOrDefault(assetClass).LotMultiplierTermKey is { } key)
            terms[key] = value;
        return JsonSerializer.SerializeToElement(terms);
    }

    private static SecurityDetailDto Security(string assetClass, JsonElement terms) =>
        new(Guid.NewGuid(), assetClass, SecurityStatusDto.Active, "X", "USD",
            JsonSerializer.SerializeToElement(new { }), terms, [], [], 1, DateTimeOffset.MinValue, null);

    private sealed class IdleStrategy : IBacktestStrategy
    {
        public string Name => "idle";
        public void Initialize(IBacktestContext ctx) { }
        public void OnTrade(Trade trade, IBacktestContext ctx) { }
        public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
        public void OnBar(HistoricalBar bar, IBacktestContext ctx) { }
        public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
        public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
        public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
        public void OnFinished(IBacktestContext ctx) { }
    }

    private sealed class FailingIdentity(Exception failure) : ISecurityIdentityQueryService
    {
        public Task<SecurityDetailDto?> GetByIdentifierAsync(
            SecurityIdentifierKind identifierKind, string identifierValue, string? provider, CancellationToken ct = default, DateTimeOffset? asOfUtc = null)
            => Task.FromException<SecurityDetailDto?>(failure);
    }
}
