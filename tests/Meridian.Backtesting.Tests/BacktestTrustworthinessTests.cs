using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Engine-level coverage for the trustworthiness features: next-bar fill timing, delisting
/// handling, and the bias-disclosure report attached to every result.
/// </summary>
public sealed class BacktestTrustworthinessTests : IDisposable
{
    private readonly string _dataRoot;
    private readonly BacktestEngine _engine;

    public BacktestTrustworthinessTests()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-trust-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataRoot);
        var catalog = new StorageCatalogService(_dataRoot, new StorageOptions());
        _engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, catalog);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    // ────────────────────────────────────────────────────────────────────────
    // Fill timing
    // ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task NextBarTiming_OrderPlacedOnBar_DoesNotFillUntilNextBar()
    {
        WriteBars("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3), basePrice: 100m);

        var strategy = new BuyOnFirstBarStrategy("AAPL", quantity: 10);
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 3),
            DataRoot: _dataRoot);

        var result = await _engine.RunAsync(request, strategy);

        result.Fills.Should().HaveCount(1);
        DateOnly.FromDateTime(result.Fills[0].FilledAt.UtcDateTime).Should().Be(new DateOnly(2024, 1, 3),
            "an order signalled on the Jan 2 bar must not fill until the Jan 3 bar under next-bar timing");
    }

    [Theory]
    [InlineData(TimeInForce.ImmediateOrCancel, 0)]
    [InlineData(TimeInForce.FillOrKill, 0)]
    [InlineData(TimeInForce.GoodTilCancelled, 1)]
    public async Task ImmediateOrder_NotFillableOnItsFirstExecutableBar_DoesNotFillOnALaterBar(
        TimeInForce timeInForce, int expectedFills)
    {
        // Jan 2: the signal bar. Jan 3: trades 95-105, so a buy limit at 90 cannot fill.
        // Jan 4: trades 80-90, where the same limit would fill if the order were still working.
        WriteBars("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3), basePrice: 100m);
        WriteBars("AAPL", new DateOnly(2024, 1, 4), new DateOnly(2024, 1, 4), basePrice: 85m);

        var strategy = new LimitBuyOnFirstBarStrategy("AAPL", quantity: 10, limitPrice: 90m, timeInForce);
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 4),
            DataRoot: _dataRoot);

        var result = await _engine.RunAsync(request, strategy);

        result.Fills.Should().HaveCount(expectedFills,
            timeInForce == TimeInForce.GoodTilCancelled
                ? "a resting order keeps working until its limit is reached"
                : "an immediate order that cannot fill on its first executable bar is cancelled");
    }

    [Fact]
    public async Task NextBarTiming_SingleBar_OrderNeverFills()
    {
        WriteBars("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2), basePrice: 100m);

        var strategy = new BuyOnFirstBarStrategy("AAPL", quantity: 10);
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 2),
            DataRoot: _dataRoot);

        var result = await _engine.RunAsync(request, strategy);

        result.Fills.Should().BeEmpty(
            "there is no later bar for the order to fill against, so same-bar look-ahead must not occur");
    }

    [Fact]
    public async Task SameBarTiming_OptIn_FillsOnSignalBar()
    {
        WriteBars("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2), basePrice: 100m);

        var strategy = new BuyOnFirstBarStrategy("AAPL", quantity: 10);
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 2),
            DataRoot: _dataRoot,
            FillTiming: FillTiming.SameBar);

        var result = await _engine.RunAsync(request, strategy);

        result.Fills.Should().HaveCount(1, "same-bar mode preserves the legacy fill behaviour");
        result.BiasDisclosure.Should().NotBeNull();
        result.BiasDisclosure!.Items.Should().Contain(item =>
            item.Code == "fill-timing" && item.Severity == BiasSeverity.Warning,
            "same-bar execution must be flagged as look-ahead risk");
    }

    [Fact]
    public async Task NextBarTiming_OrderPlacedAtDayEnd_FillsOnNextDaysBar()
    {
        WriteBars("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3), basePrice: 100m);

        var strategy = new BuyAtDayEndStrategy("AAPL", quantity: 10);
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 3),
            DataRoot: _dataRoot);

        var result = await _engine.RunAsync(request, strategy);

        result.Fills.Should().HaveCount(1);
        DateOnly.FromDateTime(result.Fills[0].FilledAt.UtcDateTime).Should().Be(new DateOnly(2024, 1, 3),
            "an order placed at Jan 2 day-end becomes eligible on the first Jan 3 event");
    }

    // ────────────────────────────────────────────────────────────────────────
    // Delisting handling
    // ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task DelistedSymbol_PositionIsForceLiquidatedAfterGracePeriod()
    {
        // Data ends Jan 5 but the backtest runs to Jan 20 — a delisting proxy.
        WriteBars("GONE", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 5), basePrice: 100m);

        var strategy = new BuyOnFirstBarStrategy("GONE", quantity: 10);
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 20),
            DataRoot: _dataRoot);

        var result = await _engine.RunAsync(request, strategy);

        var liquidation = result.Fills.Should().ContainSingle(fill => fill.OrderId == Guid.Empty).Subject;
        liquidation.FilledQuantity.Should().Be(-10L, "the open long must be fully closed");
        liquidation.FillPrice.Should().Be(100m, "liquidation uses the last observed price when no haircut is configured");
        // The grace period counts missed sessions (backtesting-002). Data ends Friday Jan 5; with no
        // other symbol trading, weekdays Jan 8-12 are the five grace sessions, so the sixth missed
        // session, Monday Jan 15, liquidates.
        DateOnly.FromDateTime(liquidation.FilledAt.UtcDateTime).Should().Be(new DateOnly(2024, 1, 15),
            "liquidation triggers at the first day-end more than 5 missed sessions past the last data date (Jan 5)");

        result.Snapshots.Last().Positions.Should().NotContainKey("GONE");

        result.BiasDisclosure.Should().NotBeNull();
        var recordedLiquidation = result.BiasDisclosure!.DelistingLiquidations.Should().ContainSingle().Subject;
        recordedLiquidation.Symbol.Should().Be("GONE");
        recordedLiquidation.LastDataDate.Should().Be(new DateOnly(2024, 1, 5));
        recordedLiquidation.Quantity.Should().Be(10L);
        result.BiasDisclosure.Items.Should().Contain(item => item.Code == "delisting-liquidations");
    }

    [Fact]
    public async Task DelistedSymbol_HaircutIsAppliedAgainstThePosition()
    {
        WriteBars("GONE", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 5), basePrice: 100m);

        var strategy = new BuyOnFirstBarStrategy("GONE", quantity: 10);
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 20),
            DataRoot: _dataRoot,
            DelistingHaircutPercent: 0.25m);

        var result = await _engine.RunAsync(request, strategy);

        var liquidation = result.Fills.Should().ContainSingle(fill => fill.OrderId == Guid.Empty).Subject;
        liquidation.FillPrice.Should().Be(75m, "a 25% haircut against a long position reduces the 100 last price to 75");
    }

    [Fact]
    public async Task DelistedSymbol_FullHaircut_WritesOffTheRetainedBasisWithoutCashProceeds()
    {
        WriteBars("GONE", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 5), basePrice: 100m);
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 20),
            DataRoot: _dataRoot,
            SlippageBasisPoints: 0m,
            DelistingHaircutPercent: 1m);

        var result = await _engine.RunAsync(request, new BuyOnFirstBarStrategy("GONE", quantity: 10));

        result.Fills.Should().ContainSingle(fill => fill.OrderId == Guid.Empty && fill.FillPrice == 0m);
        result.Snapshots.Last().Positions.Should().NotContainKey("GONE");
        result.Ledger.GetBalance(LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("GONE"), BacktestDefaults.DefaultBrokerageAccountId))
            .Should().Be(0m);
        result.Ledger.GetBalance(LedgerAccounts.RealizedLossFor(BacktestDefaults.DefaultBrokerageAccountId))
            .Should().Be(1_000m);
        var liquidation = result.Ledger.GetJournalEntries(new LedgerQuery(OrderId: Guid.Empty)).Should().ContainSingle().Subject;
        liquidation.IsBalanced.Should().BeTrue();
        liquidation.Lines.Should().OnlyContain(line => line.Account.Name != "Cash");

        var cash = await _engine.RunAsync(request, new NoTradeStrategy());
        StrategyStudyRun Study(string id, BacktestResult replay) =>
            new(id, replay.ResearchWorkingSet?.DatasetIdentity ?? "delisting", "full-haircut", "USD", replay);
        StrategyComparison Compare(BacktestResult trial) =>
            StrategyStudy.Compare(Study("cash", cash), [Study("long", trial)], new(3));

        var comparison = Assert.Single(Compare(result).Comparisons);
        Assert.Equal(-1_000m, comparison.Change.Trading);
        Assert.Equal(-1_000m - result.Metrics.TotalCommissions + comparison.Change.Funding, comparison.Change.Net);
        Assert.Null(comparison.Change.ExecutionPrice);
        Assert.Throws<ArgumentException>(() => Compare(result with { BiasDisclosure = null }));
        var disclosure = result.BiasDisclosure!;
        var exit = Assert.Single(disclosure.DelistingLiquidations);
        Assert.Throws<ArgumentException>(() => Compare(result with
        {
            BiasDisclosure = disclosure with { DelistingLiquidations = [exit with { Quantity = -exit.Quantity }] }
        }));
    }

    [Fact]
    public async Task DelistedSymbol_HoldPolicy_KeepsPositionAndWarnsInDisclosure()
    {
        WriteBars("GONE", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 5), basePrice: 100m);

        var strategy = new BuyOnFirstBarStrategy("GONE", quantity: 10);
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 20),
            DataRoot: _dataRoot,
            DelistingPolicy: DelistingPolicy.Hold);

        var result = await _engine.RunAsync(request, strategy);

        result.Fills.Should().NotContain(fill => fill.OrderId == Guid.Empty, "the Hold policy never force-liquidates");
        result.Snapshots.Last().Positions.Should().ContainKey("GONE");
        result.BiasDisclosure!.Items.Should().Contain(item =>
            item.Code == "delisting-policy" && item.Severity == BiasSeverity.Warning,
            "holding delisted names at stale marks must be disclosed as a warning");
    }

    [Fact]
    public async Task DataGapShorterThanGracePeriod_DoesNotTriggerLiquidation()
    {
        // Data ends Jan 5, backtest ends Jan 8 — a 3-day tail, inside the 5-day grace period.
        WriteBars("GAPPY", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 5), basePrice: 100m);

        var strategy = new BuyOnFirstBarStrategy("GAPPY", quantity: 10);
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 8),
            DataRoot: _dataRoot);

        var result = await _engine.RunAsync(request, strategy);

        result.Fills.Should().NotContain(fill => fill.OrderId == Guid.Empty,
            "weekend-sized gaps must not be treated as delistings");
        result.Snapshots.Last().Positions.Should().ContainKey("GAPPY");
    }

    // ────────────────────────────────────────────────────────────────────────
    // Bias disclosure content
    // ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task DefaultRun_DisclosureDocumentsTrustworthyDefaults()
    {
        WriteBars("SPY", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3), basePrice: 470m);

        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 3),
            DataRoot: _dataRoot);

        var result = await _engine.RunAsync(request, new NoTradeStrategy());

        var disclosure = result.BiasDisclosure;
        disclosure.Should().NotBeNull();
        disclosure!.FillTiming.Should().Be(FillTiming.NextBar);
        disclosure.FillConservatism.Should().Be(FillConservatism.Conservative);
        disclosure.DelistingPolicy.Should().Be(DelistingPolicy.LiquidateAtLastPrice);
        disclosure.UniverseSource.Should().Be(BiasDisclosureReport.UniverseSourceDiscovered,
            "no explicit symbol list was supplied");

        disclosure.Items.Should().Contain(item => item.Code == "fill-timing" && item.Severity == BiasSeverity.Info);
        disclosure.Items.Should().Contain(item => item.Code == "fill-conservatism" && item.Severity == BiasSeverity.Info);
        disclosure.Items.Should().Contain(item => item.Code == "universe" && item.Severity == BiasSeverity.Warning,
            "a disk-discovered universe is survivorship-prone and must be flagged");
        disclosure.Items.Should().Contain(item => item.Code == "corporate-actions" && item.Severity == BiasSeverity.Warning,
            "adjustment was requested but no adjustment service is configured on this engine");
        disclosure.Items.Should().Contain(item => item.Code == "in-sample");

        disclosure.Items.Should().BeInDescendingOrder(item => item.Severity, "most severe items lead the panel");
    }

    [Fact]
    public async Task ExplicitSymbolList_DisclosureMarksUniverseAsCallerFixed()
    {
        WriteBars("SPY", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3), basePrice: 470m);

        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 3),
            Symbols: ["SPY"],
            DataRoot: _dataRoot);

        var result = await _engine.RunAsync(request, new NoTradeStrategy());

        result.BiasDisclosure!.UniverseSource.Should().Be(BiasDisclosureReport.UniverseSourceExplicit);
        result.BiasDisclosure.Items.Should().Contain(item =>
            item.Code == "universe" && item.Severity == BiasSeverity.Caution);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecycledTicker_RefusesBeforeResolvingTicks_EvenWithInactiveOwner(bool strict)
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var day = new DateOnly(2024, 1, 2);
        var end = new DateTimeOffset(2024, 1, 3, 0, 0, 0, TimeSpan.Zero);
        WriteBars("SPY", day, day.AddDays(1), basePrice: 470m);
        var identity = new DatedIdentityQuery(second, end)
        {
            Owners = [new(first, false), new(second, true)]
        };
        var trading = new RecordingTradingParametersQuery();
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
            new StorageCatalogService(_dataRoot, new StorageOptions()), trading, securityIdentityQueryService: identity);
        var request = new BacktestRequest(From: day, To: day.AddDays(1), Symbols: ["SPY"],
            DataRoot: _dataRoot, FailOnUnknownSymbols: strict);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RunAsync(request, new NoTradeStrategy()));

        error.Message.Should().Contain("SPY").And.Contain(first.ToString()).And.Contain(second.ToString());
        identity.Window.Should().Be(("SPY", end.AddDays(-1), end.AddDays(1).AddTicks(-1)));
        identity.AsOfRequests.Should().BeEmpty();
        trading.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EndDateResolution_WithoutMatchingWindowEvidence_Refuses(bool noOwners)
    {
        var day = new DateOnly(2024, 1, 2);
        var cutoff = new DateTimeOffset(2024, 1, 2, 0, 0, 0, TimeSpan.Zero);
        WriteBars("SPY", day, day, basePrice: 470m);
        var identity = new DatedIdentityQuery(Guid.NewGuid(), cutoff)
        {
            Owners = noOwners ? [] : [new(Guid.NewGuid(), true)]
        };
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
            new StorageCatalogService(_dataRoot, new StorageOptions()), securityMasterQueryService: null,
            securityIdentityQueryService: identity);
        var request = new BacktestRequest(From: day, To: day, Symbols: ["SPY"], DataRoot: _dataRoot);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RunAsync(request, new NoTradeStrategy()));
        error.Message.Should().Contain("SPY").And.Contain("ownership claim");
    }

    [Fact]
    public async Task SeparateSecurityContracts_ResolveUniverseAndTradingParametersAtReplayCutoff()
    {
        var from = new DateOnly(2024, 1, 2);
        var to = new DateOnly(2024, 1, 3);
        var cutoff = new DateTimeOffset(2024, 1, 3, 0, 0, 0, TimeSpan.Zero);
        var securityId = Guid.NewGuid();
        WriteBars("SPY", from, to, basePrice: 470m);
        var identity = new DatedIdentityQuery(securityId, cutoff) { Owners = [new(securityId, true)] };
        var trading = new RecordingTradingParametersQuery();
        var catalog = new StorageCatalogService(_dataRoot, new StorageOptions());
        var engine = new BacktestEngine(
            NullLogger<BacktestEngine>.Instance, catalog, trading, securityIdentityQueryService: identity);
        var request = new BacktestRequest(
            From: from, To: to, Symbols: ["SPY"], DataRoot: _dataRoot, FailOnUnknownSymbols: true);

        var result = await engine.RunAsync(request, new NoTradeStrategy());

        identity.AsOfRequests.Should().Equal(new DateTimeOffset?[] { cutoff },
            "the tick query must reuse the preflight security rather than resolve the ticker twice");
        trading.Requests.Should().ContainSingle().Which.Should().Be((securityId, cutoff));
        var observation = result.EngineMetadata!.InputCoverage!.SecurityInputs.Should().ContainSingle().Subject;
        observation.WindowOwnerId.Should().Be(securityId);
        observation.IdentityAsOf.Should().Be(cutoff);
        observation.SecurityId.Should().Be(securityId);
        observation.IdentityLookup.Should().Be(ReplayIdentityLookup.WindowChecked);
        observation.TickLookup.Should().Be(ReplayTickLookup.PointOnly);
        observation.TickChanges.Should().ContainSingle().Which.EffectiveAt.Should().Be(cutoff);
        observation.Multiplier.Should().Be(1m);
        result.BiasDisclosure!.SymbolsMissingFromSecurityMaster.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Option")]
    [InlineData("Future")]
    public async Task KnownContractSecurity_RejectsIncompatiblePricingBeforeReplay(string assetClass)
    {
        var from = new DateOnly(2024, 1, 2);
        var to = new DateOnly(2024, 1, 3);
        var cutoff = new DateTimeOffset(2024, 1, 3, 0, 0, 0, TimeSpan.Zero);
        WriteBars("X", from, to, basePrice: 100m);
        var identity = new DatedIdentityQuery(Guid.NewGuid(), cutoff, assetClass);
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
            new StorageCatalogService(_dataRoot, new StorageOptions()),
            new RecordingTradingParametersQuery(), securityIdentityQueryService: identity);
        var request = new BacktestRequest(From: from, To: to, Symbols: ["X"], DataRoot: _dataRoot);

        var act = () => engine.RunAsync(request, new BuyOnFirstBarStrategy("X", 10));

        await act.Should().ThrowAsync<NotSupportedException>()
            .WithMessage("*compatible asset pricing model*");
    }

    [Fact]
    public async Task KnownBondSecurity_BooksFaceValueLotsAtPercentOfPar()
    {
        var from = new DateOnly(2024, 1, 2);
        var to = new DateOnly(2024, 1, 3);
        var cutoff = new DateTimeOffset(2024, 1, 3, 0, 0, 0, TimeSpan.Zero);
        WriteBars("BOND", from, to, basePrice: 101.25m);
        var identity = new DatedIdentityQuery(Guid.NewGuid(), cutoff, "Bond");
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
            new StorageCatalogService(_dataRoot, new StorageOptions()),
            new RecordingTradingParametersQuery(), securityIdentityQueryService: identity);
        var request = new BacktestRequest(From: from, To: to, Symbols: ["BOND"], DataRoot: _dataRoot,
            InitialCash: 1_000_000m, CommissionKind: BacktestCommissionKind.Free);

        var result = await engine.RunAsync(request, new BuyOnFirstBarStrategy("BOND", 100_000));

        var fill = result.Fills.Should().ContainSingle().Which;
        var snapshot = result.Snapshots.Last();
        var position = snapshot.Positions["BOND"];
        var lot = position.OpenLots!.Should().ContainSingle().Which;
        lot.UnitKind.Should().Be(SecurityLotUnitKind.FaceValue);
        lot.Quantity.Should().Be(100_000m);
        lot.CostBasis().Should().Be(100_000m * fill.FillPrice / 100m);
        snapshot.Cash.Should().Be(1_000_000m - 100_000m * fill.FillPrice / 100m,
            "100,000 face at a percent-of-par quote settles face × price / 100, not face × price");
        position.AverageCostBasis.Should().Be(fill.FillPrice, "average cost stays in the percent-of-par quote convention");
        snapshot.LongMarketValue.Should().Be(100_000m * 101.25m / 100m, "the position marks at the last bar close");
    }

    [Fact]
    public async Task KnownFundSecurity_OpensUnitsFromSecurityDefinition()
    {
        var from = new DateOnly(2024, 1, 2);
        var to = new DateOnly(2024, 1, 3);
        var cutoff = new DateTimeOffset(2024, 1, 3, 0, 0, 0, TimeSpan.Zero);
        WriteBars("FUND", from, to, basePrice: 100m);
        var identity = new DatedIdentityQuery(Guid.NewGuid(), cutoff, "InvestmentFund");
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
            new StorageCatalogService(_dataRoot, new StorageOptions()),
            new RecordingTradingParametersQuery(), securityIdentityQueryService: identity);
        var request = new BacktestRequest(From: from, To: to, Symbols: ["FUND"], DataRoot: _dataRoot);

        var result = await engine.RunAsync(request, new BuyOnFirstBarStrategy("FUND", 10));

        var lot = result.Snapshots.Last().Positions["FUND"].OpenLots!.Should().ContainSingle().Which;
        lot.UnitKind.Should().Be(SecurityLotUnitKind.Units);
        lot.Multiplier.Should().Be(1m);
    }

    [Fact]
    public async Task EmptyUniverse_ResultStillCarriesDisclosure()
    {
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 3),
            DataRoot: _dataRoot);

        var result = await _engine.RunAsync(request, new NoTradeStrategy());

        result.TotalEventsProcessed.Should().Be(0);
        result.BiasDisclosure.Should().NotBeNull("even an empty run must disclose its assumptions");
    }

    // ────────────────────────────────────────────────────────────────────────
    // Fixture helpers
    // ────────────────────────────────────────────────────────────────────────

    private sealed class DatedIdentityQuery(Guid securityId, DateTimeOffset cutoff, string assetClass = "Equity") : ISecurityIdentityQueryService
    {
        public IReadOnlyList<SecurityIdentityClaim>? Owners { get; init; }
        public (string Symbol, DateTimeOffset From, DateTimeOffset Through) Window { get; private set; }

        public Task<IReadOnlyList<SecurityIdentityClaim>?> FindTickerOwnersAsync(
            string ticker, DateTimeOffset from, DateTimeOffset through, CancellationToken ct = default)
        {
            Window = (ticker, from, through);
            return Task.FromResult(Owners);
        }

        public List<DateTimeOffset?> AsOfRequests { get; } = [];

        public Task<SecurityDetailDto?> GetByIdentifierAsync(
            SecurityIdentifierKind identifierKind, string identifierValue, string? provider,
            CancellationToken ct = default, DateTimeOffset? asOfUtc = null)
        {
            AsOfRequests.Add(asOfUtc);
            SecurityDetailDto? detail = asOfUtc == cutoff
                ? new SecurityDetailDto(
                    securityId, assetClass, SecurityStatusDto.Active, identifierValue, "USD",
                    JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { multiplier = 100m }),
                    [], [], 1L, cutoff.AddYears(-1), null)
                : null;
            return Task.FromResult(detail);
        }
    }

    private sealed class RecordingTradingParametersQuery : ISecurityTradingParametersQueryService
    {
        public List<(Guid SecurityId, DateTimeOffset AsOf)> Requests { get; } = [];

        public Task<TradingParametersDto?> GetTradingParametersAsync(
            Guid securityId, DateTimeOffset asOf, CancellationToken ct = default)
        {
            Requests.Add((securityId, asOf));
            return Task.FromResult<TradingParametersDto?>(new TradingParametersDto(
                securityId, null, 0.05m, null, null, null, null, asOf));
        }
    }

    private void WriteBars(string symbol, DateOnly from, DateOnly to, decimal basePrice)
    {
        var symbolDir = Path.Combine(_dataRoot, symbol.ToUpperInvariant());
        Directory.CreateDirectory(symbolDir);
        var filePath = Path.Combine(symbolDir, $"{symbol}_bars_{from:yyyy-MM-dd}.jsonl");

        using var writer = new StreamWriter(filePath);
        var seq = 1L;
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            var bar = new HistoricalBar(
                Symbol: symbol,
                SessionDate: date,
                Open: basePrice,
                High: basePrice + 5m,
                Low: basePrice - 5m,
                Close: basePrice,
                Volume: 1_000_000L,
                Source: "test",
                SequenceNumber: seq++);

            var evt = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "test", seq);
            writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
        }
    }
}

file sealed class BuyOnFirstBarStrategy(string symbol, long quantity) : IBacktestStrategy
{
    private bool _bought;

    public string Name => "BuyOnFirstBar";
    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }

    public void OnBar(HistoricalBar bar, IBacktestContext ctx)
    {
        if (!_bought && bar.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
        {
            ctx.PlaceOrder(new OrderRequest(symbol, quantity, OrderType.Market, TimeInForce: TimeInForce.GoodTilCancelled));
            _bought = true;
        }
    }

    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}

file sealed class LimitBuyOnFirstBarStrategy(string symbol, long quantity, decimal limitPrice, TimeInForce timeInForce) : IBacktestStrategy
{
    private bool _placed;

    public string Name => "LimitBuyOnFirstBar";
    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }

    public void OnBar(HistoricalBar bar, IBacktestContext ctx)
    {
        if (!_placed && bar.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
        {
            ctx.PlaceOrder(new OrderRequest(symbol, quantity, OrderType.Limit, LimitPrice: limitPrice, TimeInForce: timeInForce));
            _placed = true;
        }
    }

    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}

file sealed class BuyAtDayEndStrategy(string symbol, long quantity) : IBacktestStrategy
{
    private bool _bought;

    public string Name => "BuyAtDayEnd";
    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
    public void OnBar(HistoricalBar bar, IBacktestContext ctx) { }
    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }

    public void OnDayEnd(DateOnly date, IBacktestContext ctx)
    {
        if (!_bought)
        {
            ctx.PlaceOrder(new OrderRequest(symbol, quantity, OrderType.Market, TimeInForce: TimeInForce.GoodTilCancelled));
            _bought = true;
        }
    }

    public void OnFinished(IBacktestContext ctx) { }
}

file sealed class NoTradeStrategy : IBacktestStrategy
{
    public string Name => "NoTrade";
    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
    public void OnBar(HistoricalBar bar, IBacktestContext ctx) { }
    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}
