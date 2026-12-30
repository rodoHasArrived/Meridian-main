using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Meridian.Core.Serialization;
using Meridian.Backtesting.Engine;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Integration tests for <see cref="BacktestEngine"/> using real temporary JSONL data on disk.
/// Exercises the full replay loop without requiring live infrastructure: strategy callbacks,
/// order placement, fill processing, daily snapshots, and result metrics.
/// </summary>
public sealed class BacktestEngineIntegrationTests : IDisposable
{
    private readonly string _dataRoot;
    private readonly BacktestEngine _engine;

    public BacktestEngineIntegrationTests()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-backtest-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataRoot);

        var catalog = new StorageCatalogService(_dataRoot, new StorageOptions());
        _engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, catalog);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    // ------------------------------------------------------------------ //
    //  Empty universe                                                      //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task RunAsync_EmptyDataRoot_ReturnsEmptyResult()
    {
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 3),
            DataRoot: _dataRoot);

        var result = await _engine.RunAsync(request, new NoOpStrategy());

        result.Should().NotBeNull();
        result.TotalEventsProcessed.Should().Be(0);
        result.Universe.Should().BeEmpty();
        result.Fills.Should().BeEmpty();
        result.ToResolvedRealismDescriptor().SourceMixHash.Should().BeNull();
    }

    // ------------------------------------------------------------------ //
    //  Single-symbol bar replay                                           //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task RunAsync_SingleSymbolBarData_CallsOnBarForEveryBar()
    {
        WriteBarJsonl("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3), basePrice: 185m);

        var strategy = new BarTrackingStrategy();
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 3),
            DataRoot: _dataRoot);

        await _engine.RunAsync(request, strategy);

        strategy.BarsReceived.Should().Be(2, "one bar per trading day was written to disk");
        strategy.Symbols.Should().ContainSingle().Which.Should().Be("AAPL");
    }

    [Fact]
    public async Task RunAsync_SingleSymbolBarData_RecordsOneDailySnapshotPerDay()
    {
        WriteBarJsonl("SPY", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 5), basePrice: 470m);

        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 5),
            DataRoot: _dataRoot);

        var result = await _engine.RunAsync(request, new NoOpStrategy());

        result.Snapshots.Should().HaveCount(4, "one snapshot is taken at end of each of the 4 requested days");
    }

    [Theory]
    [InlineData(HistoricalPriceBasis.Raw, HistoricalPriceBasis.SplitAdjusted)]
    [InlineData(HistoricalPriceBasis.SplitAdjusted, HistoricalPriceBasis.Raw)]
    [InlineData(HistoricalPriceBasis.Unknown, HistoricalPriceBasis.Raw)]
    [InlineData(HistoricalPriceBasis.Raw, HistoricalPriceBasis.Unknown)]
    [InlineData(HistoricalPriceBasis.SplitAdjusted, HistoricalPriceBasis.DividendAdjusted)]
    public async Task RunAsync_MixedHistoricalPriceBasesForOneSymbol_RejectsBeforeConsumingMixedBar(
        HistoricalPriceBasis firstBasis, HistoricalPriceBasis secondBasis)
    {
        var from = new DateOnly(2024, 1, 2);
        WritePriceBasisBarsJsonl("SPY", from, (100m, firstBasis), (50m, secondBasis));
        var strategy = new PriceCapturingStrategy();
        var request = new BacktestRequest(from, from.AddDays(1), Symbols: ["SPY"],
            DataRoot: _dataRoot, AdjustForCorporateActions: false)
        {
            ApplyStoredCorporateActions = false
        };

        var run = () => _engine.RunAsync(request, strategy);

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*SPY*cannot mix*price bases*");
        strategy.ReceivedBars.Should().ContainSingle().Which.Close.Should().Be(100m);
    }

    [Theory]
    [InlineData(HistoricalPriceBasis.Unknown)]
    [InlineData(HistoricalPriceBasis.Raw)]
    [InlineData(HistoricalPriceBasis.SplitAdjusted)]
    [InlineData(HistoricalPriceBasis.DividendAdjusted)]
    [InlineData(HistoricalPriceBasis.FullyAdjusted)]
    public async Task RunAsync_ConsistentHistoricalPriceBasis_AllowsResearchReplay(HistoricalPriceBasis basis)
    {
        var from = new DateOnly(2024, 1, 2);
        WritePriceBasisBarsJsonl("SPY", from, (100m, basis), (100m, basis));
        var strategy = new PriceCapturingStrategy();
        var request = new BacktestRequest(from, from.AddDays(1), Symbols: ["SPY"],
            DataRoot: _dataRoot, AdjustForCorporateActions: false)
        {
            ApplyStoredCorporateActions = false
        };

        var result = await _engine.RunAsync(request, strategy);

        result.TotalEventsProcessed.Should().Be(2);
        strategy.ReceivedBars.Should().HaveCount(2).And.OnlyContain(bar => bar.PriceBasis == basis && bar.Close == 100m);
    }

    [Fact]
    public async Task RunAsync_DifferentHistoricalPriceBasesAcrossSymbols_AllowsResearchReplay()
    {
        var from = new DateOnly(2024, 1, 2);
        WritePriceBasisBarsJsonl("SPY", from, (100m, HistoricalPriceBasis.Raw), (100m, HistoricalPriceBasis.Raw));
        WritePriceBasisBarsJsonl("QQQ", from, (50m, HistoricalPriceBasis.SplitAdjusted), (50m, HistoricalPriceBasis.SplitAdjusted));
        var strategy = new PriceCapturingStrategy();
        var request = new BacktestRequest(from, from.AddDays(1), Symbols: ["SPY", "QQQ"],
            DataRoot: _dataRoot, AdjustForCorporateActions: false)
        {
            ApplyStoredCorporateActions = false
        };

        var result = await _engine.RunAsync(request, strategy);

        result.TotalEventsProcessed.Should().Be(4);
        strategy.ReceivedBars.Where(bar => bar.Symbol == "SPY").Should().HaveCount(2)
            .And.OnlyContain(bar => bar.PriceBasis == HistoricalPriceBasis.Raw);
        strategy.ReceivedBars.Where(bar => bar.Symbol == "QQQ").Should().HaveCount(2)
            .And.OnlyContain(bar => bar.PriceBasis == HistoricalPriceBasis.SplitAdjusted);
    }

    // ------------------------------------------------------------------ //
    //  Buy-and-hold order placement                                       //
    // ------------------------------------------------------------------ //

    [Theory]
    [InlineData(20)]
    [InlineData(-10)]
    public async Task RunAsync_ZeroFinancingRates_ProcessesOpenDebitOrShortThroughDayEnd(long quantity)
    {
        var from = new DateOnly(2024, 1, 5);
        WriteBarJsonl("SPY", from, from.AddDays(3), basePrice: 100m);
        var request = new BacktestRequest(from, from.AddDays(3), Symbols: ["SPY"],
            InitialCash: 1_000m, DataRoot: _dataRoot, AnnualMarginRate: 0,
            AnnualShortRebateRate: 0, CommissionKind: BacktestCommissionKind.Free,
            FillTiming: FillTiming.SameBar);

        var result = await _engine.RunAsync(request, new BuyFirstBarStrategy("SPY", quantity));

        result.Fills.Should().ContainSingle();
        result.Snapshots.Should().HaveCount(4);
        result.CashFlows.OfType<MarginInterestCashFlow>().Should().BeEmpty();
        result.CashFlows.OfType<ShortRebateCashFlow>().Should().BeEmpty();
        result.Ledger.Journal.Should().OnlyContain(journal => journal.IsBalanced);
    }

    // backtesting-009: shorts used to earn a 2% rebate by default with no borrow fee or disclosure.
    [Fact]
    public async Task RunAsync_DefaultFinancing_CreditsNoShortRebateAndDisclosesMissingBorrowCost()
    {
        var from = new DateOnly(2024, 1, 5);
        WriteBarJsonl("SPY", from, from.AddDays(3), basePrice: 100m);
        var request = new BacktestRequest(from, from.AddDays(3), Symbols: ["SPY"],
            InitialCash: 1_000m, DataRoot: _dataRoot, CommissionKind: BacktestCommissionKind.Free,
            FillTiming: FillTiming.SameBar);

        var result = await _engine.RunAsync(request, new BuyFirstBarStrategy("SPY", -10));

        result.CashFlows.OfType<ShortRebateCashFlow>().Should().BeEmpty();
        result.BiasDisclosure!.Items.Should().ContainSingle(item => item.Code == "short-financing")
            .Which.Should().Match<BiasDisclosureItem>(item =>
                item.Severity == BiasSeverity.Caution && item.Title == "Short borrow cost not modelled");
    }

    [Fact]
    public async Task RunAsync_SymbolBorrowFee_ChargesDailyOnShortValueAndDisclosesIt()
    {
        var from = new DateOnly(2024, 1, 5);
        WriteBarJsonl("SPY", from, from.AddDays(3), basePrice: 100m);
        var request = new BacktestRequest(from, from.AddDays(3), Symbols: ["SPY"],
            InitialCash: 1_000m, DataRoot: _dataRoot, AnnualMarginRate: 0,
            CommissionKind: BacktestCommissionKind.Free, FillTiming: FillTiming.SameBar)
        {
            // 36.5% a year is 0.1% a day of the short's market value.
            ShortBorrowFeeRates = new Dictionary<string, double> { ["spy"] = 0.365 }
        };

        var result = await _engine.RunAsync(request, new BuyFirstBarStrategy("SPY", -10));

        var charges = result.CashFlows.OfType<ShortRebateCashFlow>().ToArray();
        charges.Should().NotBeEmpty().And.OnlyContain(flow => flow.Amount < 0m && flow.AnnualRebateRate == -0.365);
        foreach (var charge in charges)
        {
            var close = result.Snapshots.Single(snapshot => snapshot.Date == DateOnly.FromDateTime(charge.Timestamp.UtcDateTime));
            charge.Amount.Should().BeApproximately(close.ShortMarketValue * 0.001m, 0.0000001m);
        }

        result.Metrics.TotalShortRebates.Should().Be(charges.Sum(flow => flow.Amount));
        result.Ledger.Journal.Should().OnlyContain(journal => journal.IsBalanced);
        result.BiasDisclosure!.Items.Should().ContainSingle(item => item.Code == "short-financing")
            .Which.Severity.Should().Be(BiasSeverity.Info);
    }

    [Fact]
    public async Task RunAsync_LongOnly_AddsNoShortFinancingDisclosure()
    {
        var from = new DateOnly(2024, 1, 5);
        WriteBarJsonl("SPY", from, from.AddDays(3), basePrice: 100m);
        var request = new BacktestRequest(from, from.AddDays(3), Symbols: ["SPY"],
            InitialCash: 10_000m, DataRoot: _dataRoot, CommissionKind: BacktestCommissionKind.Free,
            FillTiming: FillTiming.SameBar);

        var result = await _engine.RunAsync(request, new BuyFirstBarStrategy("SPY", 10));

        result.BiasDisclosure!.Items.Should().NotContain(item => item.Code == "short-financing");
    }

    [Theory]
    [InlineData(LotSelectionMethod.SpecificId, true)]
    [InlineData(LotSelectionMethod.Fifo, false)]
    public async Task RunAsync_SpecificIdCloseWithoutTargetLot_RelievesFifoAndDisclosesTheFallback(
        LotSelectionMethod method, bool disclosed)
    {
        var from = new DateOnly(2024, 1, 2);
        WriteBarJsonl("SPY", from, from.AddDays(3), basePrice: 100m, dailyGain: 1m);
        var request = new BacktestRequest(from, from.AddDays(3), Symbols: ["SPY"],
            DataRoot: _dataRoot, InitialCash: 10_000m, CommissionKind: BacktestCommissionKind.Free,
            FillTiming: FillTiming.SameBar,
            Accounts: [new FinancialAccount(BacktestDefaults.DefaultBrokerageAccountId, "Test brokerage",
                FinancialAccountKind.Brokerage, InitialCash: 10_000m,
                Rules: new FinancialAccountRules(LotSelection: method))]);

        var result = await _engine.RunAsync(request, new BuyTwiceThenSellStrategy("SPY"));

        result.Fills.Should().HaveCount(3);
        var fallback = result.BiasDisclosure!.Items.Where(item => item.Code == "lot-specific-id-fallback-fifo").ToArray();
        if (disclosed)
            fallback.Should().ContainSingle().Which.Title.Should().Be("1 SpecificId close(s) relieved FIFO");
        else
            fallback.Should().BeEmpty();
    }

    [Fact]
    public async Task RunAsync_CashInterestAccruesOnWeekendUsingCalendarDayBasis()
    {
        var from = new DateOnly(2024, 1, 5); // Friday through Monday includes both weekend dates.
        WriteBarJsonl("SPY", from, from.AddDays(3), basePrice: 100m);
        var request = new BacktestRequest(from, from.AddDays(3), Symbols: ["SPY"],
            DataRoot: _dataRoot, InitialCash: 1_000m,
            Accounts: [new FinancialAccount(BacktestDefaults.DefaultBrokerageAccountId, "Test brokerage",
                FinancialAccountKind.Brokerage, InitialCash: 1_000m,
                Rules: new FinancialAccountRules(AnnualCashInterestRate: 0.0365))]);

        var result = await _engine.RunAsync(request, new NoOpStrategy());

        result.CashFlows.OfType<CashInterestCashFlow>().Should().HaveCount(4);
        var expected = Enumerable.Range(0, 4).Aggregate(1_000m, (balance, _) => balance * 1.0001m);
        result.Metrics.FinalEquity.Should().BeApproximately(expected, 0.00000000001m);
        result.Snapshots.Select(snapshot => snapshot.Date).Should().Contain(from.AddDays(1)).And.Contain(from.AddDays(2));
    }

    [Fact]
    public async Task RunAsync_BuyAndHoldStrategy_ProducesPositiveEquity()
    {
        WriteBarJsonl("MSFT", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 5), basePrice: 400m, dailyGain: 1m);

        var strategy = new BuyFirstBarStrategy("MSFT", quantity: 10);
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 5),
            InitialCash: 100_000m,
            DataRoot: _dataRoot);

        var result = await _engine.RunAsync(request, strategy);

        result.Fills.Should().NotBeEmpty("the buy order should fill on the first bar");
        result.Metrics.FinalEquity.Should().BeGreaterThan(100_000m,
            "a rising stock with a long position increases total equity");
    }

    [Fact]
    public async Task RunAsync_BuyAndHoldStrategy_FillsAtBarMidpoint()
    {
        WriteBarJsonl("TSLA", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2), basePrice: 200m);

        var strategy = new BuyFirstBarStrategy("TSLA", quantity: 5);
        // Single-bar fixture: only same-bar execution can fill at all, which is exactly the
        // legacy midpoint behaviour this test documents.
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 2),
            DataRoot: _dataRoot,
            FillTiming: FillTiming.SameBar);

        var result = await _engine.RunAsync(request, strategy);

        result.Fills.Should().HaveCount(1);
        var fill = result.Fills[0];
        fill.Symbol.Should().Be("TSLA");
        fill.FilledQuantity.Should().Be(5);
        fill.FillPrice.Should().BeInRange(190m, 215m, "bar midpoint fill should land within the OHLC range");
    }

    [Fact]
    public async Task RunAsync_UsesRetainedBackfillRevisionAndDisclosesInteriorGap()
    {
        var from = new DateOnly(2024, 7, 3);
        var missing = new DateOnly(2024, 7, 5);
        var to = new DateOnly(2024, 7, 8);
        var bars = new[] { from, to }.Select(static date =>
        {
            var bar = new HistoricalBar("SPY", date, 100m, 105m, 95m, 101m, 10_000, "fixture", PriceBasis: HistoricalPriceBasis.Raw);
            return MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source);
        }).ToArray();
        var retained = BackfillBatchRevision.Create("composite", "fixture", "default", "SPY", "daily", from, to,
            "us-equity-sessions-v1", [from, missing, to], [from, to], bars.Select(BackfillBatchRevision.HashRow));
        var store = new BackfillStatusStore(_dataRoot);
        await store.Batches.PublishAsync(retained);
        var root = Path.Combine(_dataRoot, "SPY");
        Directory.CreateDirectory(root);
        await File.WriteAllLinesAsync(Path.Combine(root, $"SPY_bars_{from:yyyy-MM-dd}.jsonl"), bars.Concat([bars[0]]).Select(item =>
            JsonSerializer.Serialize(item with { BackfillRevisionId = retained.Receipt.RevisionId }, MarketDataJsonContext.HighPerformanceOptions)));

        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()),
            securityMasterQueryService: null, securityIdentityQueryService: new ListingLookup());
        var request = new BacktestRequest(From: from, To: to, DataRoot: _dataRoot, Symbols: ["SPY", "MISSING"],
            AdjustForCorporateActions: false, FillTiming: FillTiming.SameBar);

        var result = await engine.RunAsync(request, new BuyFirstBarStrategy("SPY", 5));
        result.TotalEventsProcessed.Should().Be(2, "recovery and overlapping imports can leave a repeated stamped row");
        var coverage = result.EngineMetadata!.InputCoverage!;
        coverage.RequiredSessionFraction.Should().Be(1m);
        var spy = coverage.Instruments.Should().ContainSingle(item => item.Instrument == "SPY").Which;
        spy.Status.Should().Be("Incomplete");
        spy.ExpectedSessions.Should().Be(3);
        spy.MissingSessions.Should().Equal(missing);
        coverage.Instruments.Should().Contain(item => item.Instrument == "MISSING" && item.Status == "Unknown");
        coverage.Revisions.Should().ContainSingle().Which.RevisionId.Should().Be(retained.Receipt.RevisionId);
        coverage.SourceMix.Should().Equal(new BacktestSourceCount("SPY", "FIXTURE", 2));
        result.BiasDisclosure!.Items.Select(static item => item.Title).Should().Contain(["Data incomplete", "Coverage unknown"]);
        result.Ledger.Journal.SelectMany(static item => item.Metadata.EvidenceReferences)
            .Should().Contain(evidence => evidence.EvidenceId == retained.Receipt.RevisionId &&
                                          evidence.ContentHash == retained.Receipt.ContentHash && evidence.SourceSystem == "fixture");

        var normalized = CanonicalBacktestResultNormalizer.FromNative(result);
        var json = JsonSerializer.Serialize(normalized.EngineMetadata);
        JsonSerializer.Deserialize<BacktestEngineMetadata>(json)!.InputCoverage.Should().BeEquivalentTo(coverage);
    }

    [Fact]
    public async Task RunAsync_SourceMixCountsOnlyReplayedBarsAndResolvesTheCompletedFingerprint()
    {
        var from = new DateOnly(2024, 1, 2);
        var to = from.AddDays(2);
        WriteBarJsonl("SPY", from.AddDays(-1), from.AddDays(-1), 100m, source: "unused");
        WriteBarJsonl("SPY", from, from, 100m, source: "alpaca");
        WriteBarJsonl("SPY", from.AddDays(1), from.AddDays(1), 100m, source: "ALPACA");
        WriteBarJsonl("SPY", to, to, 100m, source: "polygon");
        var request = new BacktestRequest(from, to, Symbols: ["SPY"], DataRoot: _dataRoot,
            AdjustForCorporateActions: false);

        var result = await _engine.RunAsync(request, new NoOpStrategy());

        var coverage = result.EngineMetadata!.InputCoverage!;
        coverage.SourceMix.Should().Equal(new BacktestSourceCount("SPY", "ALPACA", 2),
            new BacktestSourceCount("SPY", "POLYGON", 1));
        var reordered = coverage with { SourceMix = coverage.SourceMix!.Reverse().ToArray() };
        reordered.SourceMixHash.Should().Be(coverage.SourceMixHash);
        request.ToRealismDescriptor().SourceMixHash.Should().BeNull();
        result.ToResolvedRealismDescriptor().SourceMixHash.Should().Be(coverage.SourceMixHash).And.NotBeNull();
    }

    [Fact]
    public async Task RunAsync_LaterGridCannotRepriceAnEarlierBar()
    {
        var day = new DateOnly(2024, 1, 2);
        WriteBarJsonl("SPY", day, day.AddDays(1), basePrice: 100.03m);
        var ticks = new ChangingGrid();
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
            new StorageCatalogService(_dataRoot, new StorageOptions()),
            securityMasterQueryService: ticks, securityIdentityQueryService: new ListingLookup());
        var result = await engine.RunAsync(new BacktestRequest(
            From: day, To: day.AddDays(1), DataRoot: _dataRoot, SlippageBasisPoints: 0m,
            FillTiming: FillTiming.SameBar), new BuyFirstBarStrategy("SPY", quantity: 10));

        var coverage = result.EngineMetadata!.InputCoverage!;
        var input = coverage.SecurityInputs.Should().ContainSingle().Subject;
        input.Symbol.Should().Be("SPY");
        input.StreamVersion.Should().Be(1);
        input.IdentityLookup.Should().Be(ReplayIdentityLookup.PointOnly);
        input.TickLookup.Should().Be(ReplayTickLookup.History);
        input.TickChanges.Select(t => t.TickSize).Should().Equal(.02m, .05m);
        input.Through.Should().Be(ticks.Through);
        result.ToResolvedRealismDescriptor().SecurityInputsHash.Should().Be(coverage.SecurityInputsHash).And.NotBeNull();
        ticks.Reads.Should().Be(1);
        ticks.Through.Should().Be(new DateTimeOffset(2024, 1, 4, 0, 0, 0, TimeSpan.Zero).AddTicks(-1));
        result.Fills.Should().ContainSingle().Which.FillPrice.Should().Be(100.04m);
    }

    [Fact]
    public async Task FailedTickLookup_RetainsAnExplicitFallbackAndWarning()
    {
        var day = new DateOnly(2024, 1, 2);
        WriteBarJsonl("SPY", day, day.AddDays(1), basePrice: 100.03m);
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
            new StorageCatalogService(_dataRoot, new StorageOptions()),
            securityMasterQueryService: new FailedGrid(), securityIdentityQueryService: new ListingLookup());

        var result = await engine.RunAsync(new BacktestRequest(
            From: day, To: day.AddDays(1), DataRoot: _dataRoot, SlippageBasisPoints: 0m,
            FillTiming: FillTiming.SameBar), new BuyFirstBarStrategy("SPY", quantity: 10));

        var evidence = result.EngineMetadata!.InputCoverage!.SecurityInputs!.Single();
        evidence.TickLookup.Should().Be(ReplayTickLookup.Failed);
        evidence.TickChanges.Should().BeEmpty();
        result.BiasDisclosure!.Items.Should().Contain(row => row.Code == "backtest-security-input-failed");
    }

    private sealed class FailedGrid : ISecurityTradingParametersQueryService
    {
        public Task<TradingParametersDto?> GetTradingParametersAsync(Guid id, DateTimeOffset at, CancellationToken ct = default)
            => throw new IOException("Synthetic unavailable history");
    }

    private sealed class ChangingGrid : ISecurityTradingParametersQueryService, ISecurityTradingParameterHistory
    {
        public int Reads { get; private set; }
        public DateTimeOffset Through { get; private set; }

        public Task<TradingParametersDto?> GetTradingParametersAsync(Guid securityId, DateTimeOffset asOf, CancellationToken ct = default)
            => throw new InvalidOperationException("A replay-capable reader should load history once.");

        public Task<IReadOnlyList<TradingParametersDto>> GetTradingParameterHistoryAsync(
            Guid securityId, DateTimeOffset through, CancellationToken ct = default)
        {
            Reads++;
            Through = through;
            var start = new DateTimeOffset(2024, 1, 2, 0, 0, 0, TimeSpan.Zero);
            return Task.FromResult<IReadOnlyList<TradingParametersDto>>(
            [
                new(securityId, 1m, 0.02m, null, null, null, null, start),
                new(securityId, 1m, 0.05m, null, null, null, null, start.AddDays(1))
            ]);
        }
    }

    private sealed class ListingLookup : ISecurityIdentityQueryService
    {
        public Task<SecurityDetailDto?> GetByIdentifierAsync(SecurityIdentifierKind identifierKind, string identifierValue,
            string? provider, CancellationToken ct = default, DateTimeOffset? asOfUtc = null)
        {
            var effectiveFrom = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
            return Task.FromResult<SecurityDetailDto?>(identifierValue == "SPY" ? new SecurityDetailDto(
                Guid.Parse("3a80a6d4-7853-46d8-b0e5-9cde3b0acfee"), "Equity", SecurityStatusDto.Active, "SPY", "USD",
                JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { }),
                [new SecurityIdentifierDto(SecurityIdentifierKind.ListingId, "SPY:XNAS", true, effectiveFrom)], [], 1, effectiveFrom, null)
                : null);
        }
    }

    // ------------------------------------------------------------------ //
    //  Multi-symbol universe                                              //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task RunAsync_MultiSymbolData_UniverseContainsAllSymbols()
    {
        WriteBarJsonl("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2), basePrice: 185m);
        WriteBarJsonl("GOOG", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2), basePrice: 140m);
        WriteBarJsonl("NVDA", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2), basePrice: 495m);

        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 2),
            DataRoot: _dataRoot);

        var result = await _engine.RunAsync(request, new NoOpStrategy());

        result.Universe.Should().BeEquivalentTo(
            new[] { "AAPL", "GOOG", "NVDA" },
            opts => opts.WithoutStrictOrdering(),
            "all three symbols with JSONL data must be discovered");
    }

    [Fact]
    public async Task RunAsync_SymbolFilter_RestrictsUniverseToRequestedSymbols()
    {
        WriteBarJsonl("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2), basePrice: 185m);
        WriteBarJsonl("GOOG", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2), basePrice: 140m);

        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 2),
            Symbols: ["AAPL"],
            DataRoot: _dataRoot);

        var result = await _engine.RunAsync(request, new NoOpStrategy());

        result.Universe.Should().ContainSingle().Which.Should().Be("AAPL",
            "symbol filter must restrict universe to only requested symbols");
    }

    [Fact]
    public async Task RunAsync_EqualTimestampEvents_RespectStableSymbolOrder()
    {
        WriteEventJsonl("MSFT", new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero));
        WriteEventJsonl("AAPL", new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero));

        var strategy = new OrderedSymbolCaptureStrategy();
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 2),
            Symbols: ["MSFT", "AAPL"],
            DataRoot: _dataRoot);

        await _engine.RunAsync(request, strategy);

        strategy.BarSymbolsInArrivalOrder.Should().Equal(
            ["MSFT", "AAPL"],
            "equal-timestamp events should be ordered by stable stream/symbol order");
    }

    [Fact]
    public async Task RunAsync_EqualTimestampEvents_AreRepeatableAcrossRuns()
    {
        WriteEventJsonl("MSFT", new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero));
        WriteEventJsonl("AAPL", new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero));

        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 2),
            Symbols: ["MSFT", "AAPL"],
            DataRoot: _dataRoot);

        var firstRunStrategy = new OrderedSymbolCaptureStrategy();
        var secondRunStrategy = new OrderedSymbolCaptureStrategy();

        await _engine.RunAsync(request, firstRunStrategy);
        await _engine.RunAsync(request, secondRunStrategy);

        firstRunStrategy.BarSymbolsInArrivalOrder.Should().Equal(secondRunStrategy.BarSymbolsInArrivalOrder,
            "equal-timestamp merge ordering should be deterministic across repeated runs");
        firstRunStrategy.BarSymbolsInArrivalOrder.Should().Equal(["MSFT", "AAPL"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildSymbolStreamsAsync_SharedFlatRoot_EnumeratesPhysicalSourceOnce(bool adjust)
    {
        var timestamp = new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero);
        WriteFlatEventJsonl("AAPL", timestamp);
        WriteFlatEventJsonl("MSFT", timestamp);
        WriteFlatEventJsonl("GOOG", timestamp);
        WriteFlatEventJsonl("MSFT", timestamp.AddDays(-1));
        var adjustment = new StubCorporateActionAdjustmentService(factor: 2m);
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
            new StorageCatalogService(_dataRoot, new StorageOptions()), corporateActionAdjustment: adjustment);
        var request = new BacktestRequest(new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2),
            DataRoot: _dataRoot, Symbols: ["MSFT", "AAPL"], AdjustForCorporateActions: adjust);
        var sourceEnumerations = 0;

        async IAsyncEnumerable<MarketEvent> ReadPhysicalSource(
            string root, IReadOnlyDictionary<string, int> symbols,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            sourceEnumerations++;
            root.Should().Be(Path.GetFullPath(_dataRoot));
            await foreach (var evt in new JsonlReplayer(root, symbols).ReadEventsAsync(token))
                yield return evt;
        }

        var streams = await engine.BuildSymbolStreamsAsync(request.Symbols!, request,
            CancellationToken.None, ReadPhysicalSource);
        var events = new List<MarketEvent>();
        await foreach (var evt in MultiSymbolMergeEnumerator.MergeAsync(streams))
            events.Add(evt);

        sourceEnumerations.Should().Be(1, "symbols sharing a physical root must share its complete replay preparation");
        events.Select(static evt => evt.EffectiveSymbol).Should().Equal("MSFT", "AAPL");
        events.Select(static evt => ((HistoricalBar)evt.Payload).Close).Should().OnlyContain(price => price == (adjust ? 50m : 100m));
        adjustment.PrepareCallCount.Should().Be(adjust ? 2 : 0);
    }

    [Fact]
    public async Task BuildSymbolStreamsAsync_DefaultWindowedSource_ReplaysSameEventsAsUnwindowedReplay()
    {
        // History is wider than the request on both sides, in per-symbol and flat roots.
        WriteBarJsonl("AAPL", new DateOnly(2023, 12, 20), new DateOnly(2024, 1, 20), basePrice: 185m, dailyGain: 0.37m);
        WriteBarJsonl("MSFT", new DateOnly(2023, 12, 28), new DateOnly(2024, 1, 9), basePrice: 370m, dailyGain: -0.11m);
        WriteFlatEventJsonl("GOOG", new DateTimeOffset(2024, 1, 4, 21, 0, 0, TimeSpan.Zero));
        WriteFlatEventJsonl("NVDA", new DateTimeOffset(2024, 1, 1, 21, 0, 0, TimeSpan.Zero));
        var request = new BacktestRequest(new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 8),
            DataRoot: _dataRoot, Symbols: ["MSFT", "AAPL", "GOOG", "NVDA"]);

        static IAsyncEnumerable<MarketEvent> Unwindowed(
            string root, IReadOnlyDictionary<string, int> symbols, CancellationToken token) =>
            new JsonlReplayer(root, symbols).ReadEventsAsync(token);

        var expected = await ReadMergedJsonAsync(await _engine.BuildSymbolStreamsAsync(
            request.Symbols!, request, CancellationToken.None, Unwindowed));
        var windowed = await ReadMergedJsonAsync(await _engine.BuildSymbolStreamsAsync(
            request.Symbols!, request, CancellationToken.None));

        expected.Should().HaveCount(7 + 7 + 1, "AAPL and MSFT have one bar for each of 2 to 8 January, GOOG one, NVDA none");
        windowed.Should().Equal(expected);
    }

    private static async Task<List<string>> ReadMergedJsonAsync(IReadOnlyList<IAsyncEnumerable<MarketEvent>> streams)
    {
        var events = new List<string>();
        await foreach (var evt in MultiSymbolMergeEnumerator.MergeAsync(streams))
            events.Add(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
        return events;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_MixedFlatAndPerSymbolRoots_PreservesRequestedTieOrderWithoutDuplicates(bool adjust)
    {
        var timestamp = new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero);
        WriteFlatEventJsonl("AAPL", timestamp);
        WriteFlatEventJsonl("MSFT", timestamp);
        WriteFlatEventJsonl("GOOG", timestamp);
        WriteEventJsonl("NVDA", timestamp);
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
            new StorageCatalogService(_dataRoot, new StorageOptions()),
            corporateActionAdjustment: new StubCorporateActionAdjustmentService(factor: 2m));
        var strategy = new OrderedSymbolCaptureStrategy();
        var request = new BacktestRequest(new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2),
            DataRoot: _dataRoot, Symbols: ["MSFT", "NVDA", "AAPL"], AdjustForCorporateActions: adjust);

        var result = await engine.RunAsync(request, strategy);

        strategy.BarSymbolsInArrivalOrder.Should().Equal("MSFT", "NVDA", "AAPL");
        result.TotalEventsProcessed.Should().Be(3);
    }

    [Fact]
    public async Task RunAsync_SharedRootCorporateActions_CapturesAllSymbolsBeforePreparingAnyPlan()
    {
        var timestamp = new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero);
        WriteFlatEventJsonl("AAPL", timestamp);
        WriteFlatEventJsonl("MSFT", timestamp);
        var adjustment = new StubCorporateActionAdjustmentService(factor: 2m, onPrepare: () =>
        {
            foreach (var file in Directory.EnumerateFiles(_dataRoot, "*.jsonl"))
                File.WriteAllText(file, string.Empty);
        });
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
            new StorageCatalogService(_dataRoot, new StorageOptions()), corporateActionAdjustment: adjustment);
        var strategy = new PriceCapturingStrategy();
        var request = new BacktestRequest(new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2),
            DataRoot: _dataRoot, Symbols: ["MSFT", "AAPL"], AdjustForCorporateActions: true);

        await engine.RunAsync(request, strategy);

        strategy.ReceivedBars.Select(static bar => bar.Symbol).Should().Equal("MSFT", "AAPL");
        strategy.ReceivedBars.Should().OnlyContain(static bar => bar.Close == 50m);
        adjustment.PrepareCallCount.Should().Be(2);
    }

    [Fact]
    public async Task ReadCapturedSnapshotAsync_MalformedLine_FailsClosedWithLineEvidence()
    {
        var snapshotPath = Path.Combine(_dataRoot, "captured-snapshot.jsonl");
        var timestamp = new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero);
        var bar = new HistoricalBar(
            Symbol: "SPY",
            SessionDate: new DateOnly(2024, 1, 2),
            Open: 100m,
            High: 101m,
            Low: 99m,
            Close: 100m,
            Volume: 1_000L,
            Source: "test",
            SequenceNumber: 1L,
            PriceBasis: HistoricalPriceBasis.Raw);
        var evt = MarketEvent.HistoricalBar(timestamp, "SPY", bar, "test", 1L);
        var validLine = JsonSerializer.Serialize(
            evt,
            MarketDataJsonContext.HighPerformanceOptions);
        await File.WriteAllTextAsync(
            snapshotPath,
            validLine + Environment.NewLine + "{\"truncated\":");

        Func<Task> replay = async () =>
        {
            await foreach (var _ in BacktestEngine.ReadCapturedSnapshotAsync(
                               snapshotPath,
                               CancellationToken.None))
            {
            }
        };

        await replay.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*invalid JSON at line 2*");
    }

    // ------------------------------------------------------------------ //
    //  UTC date boundary filtering (regression: FilterBySymbolAndDate    //
    //  must use UtcDateTime.Date, not LocalDateTime.Date)                //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Regression test: FilterBySymbolAndDate must use UtcDateTime.Date, not LocalDateTime.Date.
    /// An event whose UTC date is 2024-01-16 (but whose embedded offset would produce a different
    /// LocalDateTime on a non-UTC machine) must be excluded from a backtest requested only through
    /// 2024-01-15.
    /// </summary>
    [Fact]
    public async Task RunAsync_EventTimestampCrossesUtcMidnight_ExcludedByUtcDate()
    {
        // Bar whose UTC timestamp is 2024-01-16T00:00:00Z (i.e. the next day in UTC).
        // If filtering used LocalDateTime the date on this machine would still be 2024-01-16 in UTC
        // (no offset difference), but an offset of -01:00 shifts LocalDateTime to 2024-01-15 23:00
        // while UtcDateTime remains 2024-01-16 00:00.  Prove the correct path is taken.
        var ts = new DateTimeOffset(2024, 1, 16, 0, 0, 0, TimeSpan.FromHours(-1));
        // ts.LocalDateTime = 2024-01-15 23:00:00 (offset -01:00)
        // ts.UtcDateTime   = 2024-01-16 00:00:00

        WriteEventJsonl("SPY", ts);

        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 15),
            To: new DateOnly(2024, 1, 15),   // range is ONLY Jan 15
            DataRoot: _dataRoot);

        var strategy = new BarTrackingStrategy();
        await _engine.RunAsync(request, strategy);

        strategy.BarsReceived.Should().Be(0,
            "the event's UTC date is 2024-01-16, which is outside the requested range ending on 2024-01-15; " +
            "LocalDateTime would incorrectly classify it as 2024-01-15 — the filter must use UtcDateTime");
    }

    /// <summary>
    /// Regression test: an event whose UTC date falls exactly on the last requested day must be
    /// included even when its LocalDateTime (in a positive-offset timezone) would push it past that
    /// boundary.
    /// </summary>
    [Fact]
    public async Task RunAsync_EventTimestampOnLastDay_IncludedByUtcDate()
    {
        // UTC date 2024-01-15 23:00:00Z — local time on a UTC+2 machine would be 2024-01-16 01:00
        // (next day), but the filter must include it because UtcDateTime.Date = 2024-01-15.
        var ts = new DateTimeOffset(2024, 1, 15, 23, 0, 0, TimeSpan.Zero);

        WriteEventJsonl("SPY", ts);

        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 15),
            To: new DateOnly(2024, 1, 15),
            DataRoot: _dataRoot);

        var strategy = new BarTrackingStrategy();
        await _engine.RunAsync(request, strategy);

        strategy.BarsReceived.Should().Be(1,
            "the event's UTC date is 2024-01-15, which is within the requested range; " +
            "LocalDateTime in a positive-offset timezone would wrongly push it to 2024-01-16");
    }

    // ------------------------------------------------------------------ //
    //  Fill rejection does not crash the engine (regression: domain       //
    //  violations from ProcessFill must be caught; backtest continues)   //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Regression test: when a strategy places a short-sell order on an account that has
    /// AllowShortSelling=false, SimulatedPortfolio.ProcessFill throws InvalidOperationException.
    /// The engine must catch this domain violation, log a warning, and continue the replay loop
    /// rather than propagating the exception to the caller.
    /// </summary>
    [Fact]
    public async Task RunAsync_StrategyAttemptsShortSellOnRestrictedAccount_RunCompletesWithoutException()
    {
        WriteBarJsonl("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 4), basePrice: 185m);

        var restrictedAccount = new FinancialAccount(
            BacktestDefaults.DefaultBrokerageAccountId,
            "No-Short Brokerage",
            FinancialAccountKind.Brokerage,
            InitialCash: 100_000m,
            Rules: new FinancialAccountRules(AllowMargin: true, AllowShortSelling: false));

        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 4),
            DataRoot: _dataRoot,
            Accounts: [restrictedAccount]);

        var strategy = new ShortFirstBarStrategy("AAPL", quantity: 10);

        // Must NOT throw — the engine catches InvalidOperationException from ProcessFill and
        // discards the fill instead of surfacing it as a backtest failure.
        var result = await _engine.RunAsync(request, strategy);

        result.Should().NotBeNull("RunAsync must complete normally");
        result.Fills.Should().BeEmpty(
            "the short-sell fill was rejected by the account rule; no fills should be recorded");
    }

    [Fact]
    public async Task RunAsync_RejectedMarketImpactSlices_DoNotRemoveRemainingOrderQuantity()
    {
        WriteCustomBarJsonl(
            "AAPL",
            (new DateOnly(2024, 1, 2), 100m, 100m, 100m, 100m, 40),
            (new DateOnly(2024, 1, 3), 1m, 1m, 1m, 1m, 40));

        var restrictedAccount = new FinancialAccount(
            BacktestDefaults.DefaultBrokerageAccountId,
            "No-Margin Brokerage",
            FinancialAccountKind.Brokerage,
            InitialCash: 500m,
            Rules: new FinancialAccountRules(AllowMargin: false, AllowShortSelling: true));

        // Same-bar timing keeps the regression scenario intact: the first slices must be
        // accepted/rejected against the expensive first bar, then complete on the cheap second bar.
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 3),
            DataRoot: _dataRoot,
            Accounts: [restrictedAccount],
            FillTiming: FillTiming.SameBar,
            // Uncapped: the scenario is about slice rejection, not the default 10% volume cap.
            MaxParticipationRate: 0m);

        var strategy = new BuyFirstBarWithMarketImpactGtcStrategy("AAPL", quantity: 20);
        var result = await _engine.RunAsync(request, strategy);

        result.Fills.Sum(static fill => fill.FilledQuantity).Should().Be(20,
            "the first accepted slice should keep the order pending so remaining quantity can fill later");
    }

    [Theory]
    [InlineData(TimeInForce.FillOrKill, true, 2000, 0)]
    [InlineData(TimeInForce.GoodTilCancelled, false, 2000, 0)]
    [InlineData(TimeInForce.FillOrKill, true, 2001, 5)]
    public async Task RunAsync_AllOrNone_RequiresFundingForEverySliceBeforeBooking(
        TimeInForce duration, bool allowPartial, decimal initialCash, int expectedSlices)
    {
        var date = new DateOnly(2024, 1, 2);
        WriteCustomBarJsonl("AAPL", (date, 100m, 100m, 100m, 100m, 40));
        var account = new FinancialAccount(BacktestDefaults.DefaultBrokerageAccountId,
            "No margin", FinancialAccountKind.Brokerage, InitialCash: initialCash,
            Rules: new FinancialAccountRules(AllowMargin: false));
        var request = new BacktestRequest(date, date, DataRoot: _dataRoot, Accounts: [account],
            FillTiming: FillTiming.SameBar, SlippageBasisPoints: 0m, MarketImpactCoefficient: 0m,
            CommissionMinimum: 1m, MaxParticipationRate: 0m);
        var strategy = new BuyFirstBarWithMarketImpactGtcStrategy("AAPL", 20, duration, allowPartial);

        var result = await _engine.RunAsync(request, strategy);

        result.Fills.Should().HaveCount(expectedSlices);
        result.Metrics.TotalCommissions.Should().Be(expectedSlices > 0 ? 1m : 0m);
        result.Snapshots.Single().Cash.Should().Be(expectedSlices > 0 ? 0m : initialCash);
    }

    [Theory]
    [InlineData(102, 0)]
    [InlineData(150, 1)]
    public async Task RunAsync_RejectedBookSlice_DoesNotConsumeCommissionMinimum(decimal initialCash, int acceptedFills)
    {
        var date = new DateOnly(2024, 1, 2);
        var timestamp = new DateTimeOffset(2024, 1, 2, 15, 0, 0, TimeSpan.Zero);
        var symbolDirectory = Path.Combine(_dataRoot, "SPY");
        Directory.CreateDirectory(symbolDirectory);
        var snapshot = new LOBSnapshot(timestamp, "SPY",
            Bids: [new OrderBookLevel(OrderBookSide.Bid, 0, 99m, 100)],
            Asks: [new OrderBookLevel(OrderBookSide.Ask, 0, 100m, 100),
                new OrderBookLevel(OrderBookSide.Ask, 1, 101m, 1)]);
        var evt = MarketEvent.L2Snapshot(timestamp, "SPY", snapshot, source: "TEST");
        await File.WriteAllTextAsync(Path.Combine(symbolDirectory, "SPY_l2snapshot_2024-01-02.jsonl"),
            JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions) + "\n");
        var account = new FinancialAccount(BacktestDefaults.DefaultBrokerageAccountId,
            "No margin", FinancialAccountKind.Brokerage, InitialCash: initialCash,
            Rules: new FinancialAccountRules(AllowMargin: false));
        var request = new BacktestRequest(date, date, Symbols: ["SPY"], DataRoot: _dataRoot,
            Accounts: [account], CommissionMinimum: 2m, CommissionRate: 0.005m,
            FillTiming: FillTiming.SameBar);

        var result = await _engine.RunAsync(request, new BuyOnInitializeStrategy("SPY", 101));

        result.Fills.Should().HaveCount(acceptedFills);
        if (acceptedFills > 0)
        {
            result.Fills.Single().Commission.Should().Be(2m);
            result.Metrics.TotalCommissions.Should().Be(2m);
            result.Snapshots.Single().Cash.Should().Be(initialCash - 103m);
        }
        else
        {
            result.Snapshots.Single().Cash.Should().Be(initialCash,
                "the only affordable quantity still needs its order's unconsumed minimum fee");
        }
    }

    // ------------------------------------------------------------------ //
    //  Progress reporting                                                 //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task RunAsync_WithProgressCallback_ReportsCompletion()
    {
        WriteBarJsonl("SPY", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3), basePrice: 470m);

        var progressReports = new ConcurrentQueue<BacktestProgressEvent>();
        var completionReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new Progress<BacktestProgressEvent>(e =>
        {
            progressReports.Enqueue(e);
            if (e.ProgressFraction >= 1.0)
                completionReported.TrySetResult();
        });

        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 3),
            DataRoot: _dataRoot);

        await _engine.RunAsync(request, new NoOpStrategy(), progress);

        // Progress<T> posts callbacks asynchronously; await the actual completion report.
        await completionReported.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var reports = progressReports.ToArray();
        reports.Should().NotBeEmpty("progress must be reported at least once");
        reports.Should().Contain(e => e.ProgressFraction >= 1.0,
            "a completion event with FractionComplete=1 must be reported");
    }

    // ------------------------------------------------------------------ //
    //  Cancellation                                                       //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task RunAsync_CancelledBeforeStart_ThrowsOperationCanceledException()
    {
        WriteBarJsonl("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 31), basePrice: 185m);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 31),
            DataRoot: _dataRoot);

        var act = async () => await _engine.RunAsync(request, new NoOpStrategy(), ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ------------------------------------------------------------------ //
    //  Corporate action price adjustment                                  //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task RunAsync_WithStockSplitAdjustment_StrategyReceivesAdjustedBarPrices()
    {
        // Write bars with pre-split price of 200
        WriteBarJsonl("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2), basePrice: 200m);

        // Mock adjustment service that halves all prices (simulating a 2:1 split)
        var mockAdj = new StubCorporateActionAdjustmentService(factor: 2m);

        var catalog = new StorageCatalogService(_dataRoot, new StorageOptions());
        var engine = new BacktestEngine(
            NullLogger<BacktestEngine>.Instance,
            catalog,
            securityMasterQueryService: null,
            corporateActionAdjustment: mockAdj);

        var strategy = new PriceCapturingStrategy();
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 2),
            DataRoot: _dataRoot,
            AdjustForCorporateActions: true);

        await engine.RunAsync(request, strategy);

        strategy.ReceivedBars.Should().ContainSingle("one bar was written to disk");
        var bar = strategy.ReceivedBars[0];
        bar.Open.Should().Be(100m, "price should be halved by the 2:1 split adjustment (200 / 2)");
        bar.Close.Should().Be(100m, "close should also be halved");
        bar.Volume.Should().Be(2_000_000L, "volume should be doubled by the split adjustment");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorporateActionReplay_OriginalCutoffPreservesDecisionsAfterCorrection(bool cancel)
    {
        var from = new DateOnly(2024, 1, 2);
        var through = from.AddDays(2);
        WriteBarJsonl("AAPL", from, through.AddDays(1), basePrice: 200m);
        var cutoff = new DateTimeOffset(2024, 1, 4, 23, 59, 59, TimeSpan.Zero);
        var history = new RevisionHistory();
        var original = new CorporateActionDto(
            Guid.NewGuid(), history.SecurityId, "StockSplit", from.AddDays(1), null,
            null, null, 2m, null, null, null, null, null, null,
            LifecycleState: CorporateActionLifecycleStates.Confirmed)
        { RecordedAtUtc = cutoff };
        history.Rows = [original];
        var adjustment = new CorporateActionAdjustmentService(history, history,
            NullLogger<CorporateActionAdjustmentService>.Instance);
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
            new StorageCatalogService(_dataRoot, new StorageOptions()),
            securityMasterQueryService: null, corporateActionAdjustment: adjustment);
        var request = new BacktestRequest(From: from, To: through, DataRoot: _dataRoot, Symbols: ["AAPL"])
        {
            ApplyStoredCorporateActions = false,
            CorporateActions = new(cutoff)
        };

        async Task<(CorporateActionPlanEvidence Plan, List<HistoricalBar> Bars)> Run(BacktestRequest inputs)
        {
            var strategy = new PriceCapturingStrategy();
            var result = await engine.RunAsync(inputs, strategy);
            return (result.CorporateActionPlans.Single(), strategy.ReceivedBars);
        }

        var stopped = await Run(request);
        stopped.Plan.Decisions.Single().RevisionId.Should().Be(original.CorpActId);
        stopped.Plan.Decisions.Single().Information.RecordedThroughUtc.Should().Be(cutoff);
        stopped.Bars.Select(bar => bar.Open).Should().Equal(100m, 200m, 200m);

        var correction = original with
        {
            CorpActId = Guid.NewGuid(),
            SupersedesCorpActId = original.CorpActId,
            RecordedAtUtc = cutoff.AddSeconds(1),
            LifecycleState = cancel ? CorporateActionLifecycleStates.Cancelled : CorporateActionLifecycleStates.Confirmed,
            SplitRatio = cancel ? 2m : 4m
        };
        history.Rows = [correction, original];
        var replay = await Run(request);
        replay.Plan.Decisions.Should().Equal(stopped.Plan.Decisions);
        replay.Plan.ContentVersion.Should().Be(stopped.Plan.ContentVersion);
        replay.Bars.Should().BeEquivalentTo(stopped.Bars, options => options.WithStrictOrdering());

        var advanced = request with { CorporateActions = new(correction.RecordedAtUtc) };
        advanced.ToRealismDescriptor().ToCanonicalString().Should().NotBe(request.ToRealismDescriptor().ToCanonicalString());
        var revised = await Run(advanced);
        var decision = revised.Plan.Decisions.Single();
        decision.OriginalId.Should().Be(original.CorpActId);
        decision.SupersedesId.Should().Be(original.CorpActId);
        decision.RevisionId.Should().Be(correction.CorpActId);
        decision.RecordedAtUtc.Should().Be(correction.RecordedAtUtc);
        decision.Outcome.Should().Be(cancel ? "Cancelled" : "Split");
        revised.Bars.Select(bar => bar.Open).Should().Equal(cancel ? 200m : 50m, 200m, 200m);

        var restated = await Run(request with { CorporateActions = CorporateActionInformation.EndOfPeriodRestated });
        restated.Plan.Information.RecordedThroughUtc.Should().BeNull();
        restated.Plan.ContentVersion.Should().NotBe(revised.Plan.ContentVersion);
        restated.Bars.Should().BeEquivalentTo(revised.Bars, options => options.WithStrictOrdering());

        history.Rows = [correction];
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(advanced));
        history.Rows = [original, correction with { RecordedAtUtc = null }];
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(request));
    }

    [Fact]
    public async Task CorporateActionReplay_EndOfPeriodRestatedKeepsEstablishedActionRepresentation()
    {
        var from = new DateOnly(2024, 1, 2);
        var through = from.AddDays(2);
        WriteBarJsonl("AAPL", from, through.AddDays(1), basePrice: 200m);
        var recordedAt = new DateTimeOffset(2024, 1, 4, 23, 59, 59, TimeSpan.Zero);
        var history = new RevisionHistory();
        var action = new CorporateActionDto(
            Guid.NewGuid(), history.SecurityId, "StockSplit", from.AddDays(1), null,
            null, null, 2m, null, null, null, null, null, null,
            LifecycleState: CorporateActionLifecycleStates.Confirmed);
        var adjustment = new CorporateActionAdjustmentService(history, history,
            NullLogger<CorporateActionAdjustmentService>.Instance);
        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
            new StorageCatalogService(_dataRoot, new StorageOptions()),
            securityMasterQueryService: null, corporateActionAdjustment: adjustment);
        var restated = new BacktestRequest(From: from, To: through, DataRoot: _dataRoot, Symbols: ["AAPL"])
        {
            ApplyStoredCorporateActions = false,
            CorporateActions = CorporateActionInformation.EndOfPeriodRestated
        };

        async Task<CorporateActionPlanEvidence> Run(BacktestRequest inputs)
            => (await engine.RunAsync(inputs, new PriceCapturingStrategy())).CorporateActionPlans.Single();

        history.Rows = [action];
        var established = await Run(restated);
        history.RevisionQueries.Should().Be(0, "only a record-time cut-off asks for record times");
        history.OrdinaryQueries.Should().BeGreaterThan(0);

        // A source that happens to carry record times must not change the restated plan identity.
        history.Rows = [action with { RecordedAtUtc = recordedAt }];
        (await Run(restated)).ContentVersion.Should().Be(established.ContentVersion);
        history.RevisionQueries.Should().Be(0);

        var cutoff = await Run(restated with { CorporateActions = new(recordedAt) });
        history.RevisionQueries.Should().BeGreaterThan(0);
        cutoff.ContentVersion.Should().NotBe(established.ContentVersion);
        cutoff.Decisions.Single().RecordedAtUtc.Should().Be(recordedAt);
    }

    private sealed class RevisionHistory : ISecurityCorporateActionsQueryService, ISecurityResolver
    {
        public Guid SecurityId { get; } = Guid.NewGuid();
        public IReadOnlyList<CorporateActionDto> Rows { get; set; } = [];
        public int OrdinaryQueries { get; private set; }
        public int RevisionQueries { get; private set; }

        public Task<Guid?> ResolveAsync(ResolveSecurityRequest request, CancellationToken ct = default)
            => Task.FromResult<Guid?>(SecurityId);

        public Task<IReadOnlyList<CorporateActionDto>> GetCorporateActionsAsync(Guid securityId, CancellationToken ct = default)
        {
            OrdinaryQueries++;
            return Task.FromResult(Rows);
        }

        public Task<IReadOnlyList<CorporateActionDto>> GetCorporateActionRevisionsAsync(Guid securityId, CancellationToken ct = default)
        {
            RevisionQueries++;
            return Task.FromResult(Rows);
        }
    }

    [Fact]
    public async Task RunAsync_CorporateActions_PreparesCompleteWindowOnceAtEffectiveBoundary()
    {
        WriteBarJsonl(
            "AAPL",
            new DateOnly(2024, 1, 2),
            new DateOnly(2024, 1, 4),
            basePrice: 200m,
            dailyGain: 4m);
        var adjustment = new StubCorporateActionAdjustmentService(factor: 2m);
        var catalog = new StorageCatalogService(_dataRoot, new StorageOptions());
        var engine = new BacktestEngine(
            NullLogger<BacktestEngine>.Instance,
            catalog,
            securityMasterQueryService: null,
            corporateActionAdjustment: adjustment);
        var strategy = new PriceCapturingStrategy();
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 4),
            DataRoot: _dataRoot,
            AdjustForCorporateActions: true);

        await engine.RunAsync(request, strategy);

        adjustment.PrepareCallCount.Should().Be(1);
        adjustment.CallCount.Should().Be(1);
        adjustment.PreparedBars.Select(static bar => bar.SessionDate).Should().Equal(
            new DateOnly(2024, 1, 2),
            new DateOnly(2024, 1, 3),
            new DateOnly(2024, 1, 4));
        adjustment.PreparedTicker.Should().Be("AAPL");
        adjustment.PreparedEffectiveThroughUtc.Should().Be(
            new DateTimeOffset(request.To.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero));
        strategy.ReceivedBars.Should().HaveCount(3);
        strategy.ReceivedBars.Should().OnlyContain(static bar => bar.Volume == 2_000_000L);
    }

    [Fact]
    public async Task RunAsync_CorporateActions_ExecutesFromPreparedMarketDataSnapshot()
    {
        WriteBarJsonl(
            "AAPL",
            new DateOnly(2024, 1, 2),
            new DateOnly(2024, 1, 2),
            basePrice: 200m);
        var sourcePath = Path.Combine(_dataRoot, "AAPL", "AAPL_bars_2024-01-02.jsonl");
        var adjustment = new StubCorporateActionAdjustmentService(
            factor: 2m,
            onPrepare: () => File.WriteAllText(sourcePath, string.Empty));
        var catalog = new StorageCatalogService(_dataRoot, new StorageOptions());
        var engine = new BacktestEngine(
            NullLogger<BacktestEngine>.Instance,
            catalog,
            securityMasterQueryService: null,
            corporateActionAdjustment: adjustment);
        var strategy = new PriceCapturingStrategy();
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 2),
            DataRoot: _dataRoot,
            AdjustForCorporateActions: true);

        await engine.RunAsync(request, strategy);

        strategy.ReceivedBars.Should().ContainSingle();
        strategy.ReceivedBars[0].Open.Should().Be(100m,
            "execution must replay the same captured bar that was supplied during preparation");
    }

    [Fact]
    public void BuildTradeTickets_AssetEventPreservesAccountScope()
    {
        var flow = new AssetEventCashFlow(
            new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.Zero),
            25m,
            "SPY",
            AssetEventType.Dividend,
            25L,
            1m)
        {
            AccountId = "broker-b"
        };

        var ticket = BacktestEngine.BuildTradeTickets([flow]).Should().ContainSingle().Subject;

        ticket.AccountId.Should().Be("broker-b");
    }

    [Fact]
    public async Task RunAsync_WithAdjustForCorporateActionsFalse_StrategyReceivesOriginalPrices()
    {
        // Write bars with pre-split price of 200
        WriteBarJsonl("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2), basePrice: 200m);

        // Mock adjustment service would halve prices, but it should NOT be called when disabled
        var mockAdj = new StubCorporateActionAdjustmentService(factor: 2m);

        var catalog = new StorageCatalogService(_dataRoot, new StorageOptions());
        var engine = new BacktestEngine(
            NullLogger<BacktestEngine>.Instance,
            catalog,
            securityMasterQueryService: null,
            corporateActionAdjustment: mockAdj);

        var strategy = new PriceCapturingStrategy();
        var request = new BacktestRequest(
            From: new DateOnly(2024, 1, 2),
            To: new DateOnly(2024, 1, 2),
            DataRoot: _dataRoot,
            AdjustForCorporateActions: false);

        await engine.RunAsync(request, strategy);

        strategy.ReceivedBars.Should().ContainSingle();
        strategy.ReceivedBars[0].Open.Should().Be(200m, "adjustment disabled — original unadjusted price expected");
        mockAdj.CallCount.Should().Be(0, "adjustment service must not be called when AdjustForCorporateActions is false");
    }

    // ------------------------------------------------------------------ //
    //  JSONL fixture helpers                                              //
    // ------------------------------------------------------------------ //

    [Theory]
    [InlineData(null, true, false, false)]
    [InlineData("stocks", false, false, false)]
    [InlineData("stocks", true, true, false)]
    [InlineData("stocks", true, false, true)]
    [InlineData("stocks:live", true, false, true)]
    [InlineData("stocks:delayed", true, false, true)]
    [InlineData("options:delayed", true, false, false)]
    [InlineData("crypto:live", true, false, false)]
    [InlineData("forex:live", true, false, false)]
    public async Task StreamingAggregates_OnlyAdmittedWindowsContributeToSessionCoverage(
        string? feed, bool received, bool partial, bool admitted)
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        var bar = new AggregateBarPayload("SPY", at, at.AddMinutes(1), 25, 26, 24, 25, 1000, 25, 5,
            AggregateTimeframe.Minute, "POLYGON", 0)
        { Feed = feed, IsPartial = partial };
        var item = new MarketEvent(bar.EndTime, "SPY", MarketEventType.AggregateBar, bar, Source: "POLYGON",
            ReceivedAtUtc: received ? bar.EndTime.AddSeconds(2) : default);
        var dir = Directory.CreateDirectory(Path.Combine(_dataRoot, "SPY"));
        await File.WriteAllLinesAsync(Path.Combine(dir.FullName, "SPY_trade_2026-12-07.jsonl"),
            [JsonSerializer.Serialize(item, MarketDataJsonContext.HighPerformanceOptions)]);

        var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()),
            securityMasterQueryService: null, securityIdentityQueryService: new ListingLookup());
        var result = await engine.RunAsync(new BacktestRequest(From: day, To: day, DataRoot: _dataRoot,
            Symbols: ["SPY"], AdjustForCorporateActions: false), new NoOpStrategy());

        result.TotalEventsProcessed.Should().Be(admitted ? 1 : 0);
        var coverage = result.EngineMetadata!.InputCoverage!;
        var instrument = coverage.Instruments.Should().ContainSingle().Which;
        instrument.Status.Should().Be(admitted ? "Complete" : "Incomplete");
        if (admitted)
        {
            instrument.MissingSessions.Should().BeEmpty();
            coverage.SourceMix.Should().Equal(new BacktestSourceCount("SPY", "POLYGON", 1));
        }
        else
        {
            instrument.MissingSessions.Should().Equal(day);
            coverage.SourceMix.Should().BeNullOrEmpty();
        }
    }

    [Fact]
    public async Task Alpaca_PriceReportsCannotAdvanceTheSimulationOrCoverAnEmptySession()
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);
        var midnight = at.AddHours(10);
        var trade = new Trade(at, "SPY", 25m, 100, AggressorSide.Unknown, 1, Venue: "P")
        { Origin = new("sip", day, "1", "B") };
        var report = new EquityPriceReport(midnight, "SPY", EquityPriceReportKind.CorrectedConsolidatedClose,
            "sip", "P", "B", "2", 26m, 0, [" ", "9"], 11, false);
        var legacy = new HistoricalTrade("SPY", midnight, "P", 26m, 500000, "3", [" ", "M"], "B",
            Source: "alpaca")
        { Origin = new("sip", day.AddDays(1), "3", "B") };
        var dir = Directory.CreateDirectory(Path.Combine(_dataRoot, "SPY"));
        var settings = MarketDataJsonContext.HighPerformanceOptions;
        var item = MarketEvent.Trade(at, "SPY", trade, "ALPACA") with { ReceivedAtUtc = at };
        await File.WriteAllLinesAsync(Path.Combine(dir.FullName, "SPY_trade_2026-12-07.jsonl"),
            [JsonSerializer.Serialize(item, settings)]);
        var request = new BacktestRequest(From: day, To: day.AddDays(1), DataRoot: _dataRoot,
            Symbols: ["SPY"], AdjustForCorporateActions: false);
        var baseline = await _engine.RunAsync(request, new NoOpStrategy());
        var oldPrint = new Trade(midnight, "SPY", 26m, 500000, AggressorSide.Unknown, 3, Venue: "P",
            RawConditions: [" ", "M"])
        { Origin = legacy.Origin };
        var oldFlow = new OrderFlowStatistics(midnight, "SPY", 0, 0, 500000m, 26m, 0, 1, 3)
        {
            CauseId = oldPrint.NativeIdentity()
        };
        var reports = new[]
        {
            MarketEvent.Trade(midnight, "SPY", oldPrint, "ALPACA") with { ReceivedAtUtc = midnight },
            MarketEvent.OrderFlow(midnight, "SPY", oldFlow, "ALPACA") with { ReceivedAtUtc = midnight.AddSeconds(1) },
            new MarketEvent(midnight, "SPY", MarketEventType.EquityPriceReport, report, Source: "ALPACA", ReceivedAtUtc: midnight),
            new MarketEvent(midnight, "SPY", MarketEventType.HistoricalTrade, legacy, Source: "alpaca", ReceivedAtUtc: midnight)
        };
        await File.WriteAllLinesAsync(Path.Combine(dir.FullName, "SPY_trade_2026-12-08.jsonl"),
            reports.Select(r => JsonSerializer.Serialize(r, settings)));

        var actual = await _engine.RunAsync(request, new NoOpStrategy());
        baseline.TotalEventsProcessed.Should().Be(1);
        actual.TotalEventsProcessed.Should().Be(baseline.TotalEventsProcessed);
        actual.Snapshots.Select(s => (s.Date, s.Cash)).Should().Equal(baseline.Snapshots.Select(s => (s.Date, s.Cash)));
        actual.EngineMetadata!.InputCoverage!.SourceMix.Should().BeEquivalentTo(baseline.EngineMetadata!.InputCoverage!.SourceMix);
        actual.EngineMetadata.InputCoverage.Instruments.Should().BeEquivalentTo(baseline.EngineMetadata.InputCoverage.Instruments);
    }

    [Fact]
    public void CorrectionBeforeOriginal_CannotBackdateEffectivePriceEvidence()
    {
        var day = new DateOnly(2026, 12, 7);
        var ts = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        var change = new TradeAmendment(ts.AddSeconds(2), "PREF", "sip", day, "N", "A",
            "123", 25, 1000, null, "correction", "127", 24.75m, 800);
        var original = new Trade(ts, "PREF", 25, 1000, AggressorSide.Unknown, 123, "ALPACA", "N")
        {
            Origin = new("sip", day, "123", "A")
        };
        var changes = new TradeLifecycle();
        changes.Add("ALPACA", change, change.Timestamp);
        var effective = changes.Resolve("ALPACA", original).Effective!;
        var receipt = ts.AddSeconds(10);
        var evidence = new BacktestInputEvidence(_dataRoot, new Meridian.Platform.Scheduling.HistoricalSessionScheduleResolver(null));
        evidence.Observe(MarketEvent.Trade(receipt, "PREF", effective, "ALPACA") with { ReceivedAtUtc = receipt });
        evidence.PriceInputEvidence("PREF", receipt.AddTicks(-1)).Should().BeEmpty();
        var price = evidence.PriceInputEvidence("PREF", receipt).Should().ContainSingle().Which;
        price.ObservedAt.Should().Be(receipt);
        price.ContentHash.Should().Be(change.Identity());
    }

    [Fact]
    public async Task StreamingReceipts_DoNotRestateEarlierDecisionsOrReplayFills()
    {
        var day = new DateOnly(2026, 12, 7);
        var ts = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        var print = new Trade(ts, "PREF", 25, 1000, AggressorSide.Unknown, 123, "ALPACA", "N")
        {
            Origin = new("sip", day, "123", "A")
        };
        var trade = MarketEvent.Trade(ts, "PREF", print, "ALPACA") with { ReceivedAtUtc = ts.AddSeconds(1) };
        var change = new TradeAmendment(ts.AddSeconds(2), "PREF", "sip", day, "N", "A",
            "123", 25, 1000, null, "correction", "127", 24.75m, 800);
        var cancel = new TradeAmendment(ts.AddSeconds(3), "PREF", "sip", day, "N", "A",
            "127", 24.75m, 800, null, "C");
        var original = new AggregateBarPayload("PREF", ts, ts.AddMinutes(1), 25, 26, 24, 25, 1000, 25, 4,
            AggregateTimeframe.Minute, "POLYGON", 0)
        { Feed = "stocks" };
        var bar = new MarketEvent(original.EndTime, "PREF", MarketEventType.AggregateBar, original,
            Source: "POLYGON", ReceivedAtUtc: ts.AddSeconds(62));
        var second = bar with
        {
            Payload = original with { StartTime = ts.AddSeconds(59), Timeframe = AggregateTimeframe.Second, Volume = 10 },
            ReceivedAtUtc = ts.AddSeconds(69)
        };
        var revised = bar with { Payload = original with { Close = 25.10m, Volume = 1500 }, ReceivedAtUtc = ts.AddSeconds(75) };
        MarketEvent Quote(int seconds, decimal bid)
        {
            var at = ts.AddSeconds(seconds);
            var quote = BboQuotePayload.FromUpdate(at, "PREF", bid, 3, bid > 0 ? bid + 2m : 0m, 1, seconds) with
            {
                Origin = new("stocks", QuoteSizeUnit.Shares, null, null, null, null, null, null)
            };
            return MarketEvent.BboQuote(at, "PREF", quote, "POLYGON") with { ReceivedAtUtc = at };
        }
        var oldQuote = Quote(90, 30);
        WriteStream("PREF", trade, trade with { ReceivedAtUtc = ts.AddSeconds(3) },
            new MarketEvent(change.Timestamp, "PREF", MarketEventType.TradeAmendment, change,
                Source: "ALPACA", ReceivedAtUtc: ts.AddSeconds(10)),
            new MarketEvent(cancel.Timestamp, "PREF", MarketEventType.TradeAmendment, cancel,
                Source: "ALPACA", ReceivedAtUtc: ts.AddSeconds(20)), second, revised, bar, bar with { ReceivedAtUtc = ts.AddSeconds(80) },
            oldQuote, Quote(95, 0), oldQuote with { ReceivedAtUtc = ts.AddSeconds(99) });
        WriteStream("CLOCK", new[] { 5, 15, 25, 65, 76, 81, 92, 101 }.Select(seconds =>
        {
            var at = ts.AddSeconds(seconds);
            return MarketEvent.BboQuote(at, "CLOCK", BboQuotePayload.FromUpdate(at, "CLOCK", 1, 1, 2, 1, seconds), "test");
        }).ToArray());

        var strategy = new ReceiptStrategy();
        var result = await _engine.RunAsync(new BacktestRequest(From: day, To: day, DataRoot: _dataRoot,
            Symbols: ["PREF", "CLOCK"]), strategy);
        strategy.Observed.Should().Equal(25m, 24.75m, null, 25m, 25.10m, 25.10m, 31m, null);
        strategy.PrintCount.Should().Be(1);
        result.TotalEventsProcessed.Should().Be(13); // eight probes, a print, two windows and two quotes

        void WriteStream(string symbol, params MarketEvent[] events)
        {
            var dir = Directory.CreateDirectory(Path.Combine(_dataRoot, symbol));
            File.WriteAllLines(Path.Combine(dir.FullName, $"{symbol}_trade_2026-12-07.jsonl"),
                events.Select(e => JsonSerializer.Serialize(e, MarketDataJsonContext.HighPerformanceOptions)));
        }
    }

    [Fact]
    public async Task ReceiptOrder_ClockTieRedeliveryCannotRestoreAnEarlierMidpoint()
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        var first = BboQuotePayload.FromUpdate(at, "PREF", 24, 100, 26, 100, 1) with
        {
            Origin = new("sip", QuoteSizeUnit.RoundLots, null, null, null, null, null, null)
        };
        var changed = first with { BidPrice = 25m, MidPrice = 25.5m, Spread = 1m, SequenceNumber = 2 };
        var quotes = new[] { first, changed, first with { SequenceNumber = 3 } };
        var directory = Directory.CreateDirectory(Path.Combine(_dataRoot, "PREF"));
        var events = quotes.Select((item, i) => MarketEvent.BboQuote(at, "PREF", item, "ALPACA") with
        { ReceivedAtUtc = at.AddSeconds(i + 1) });
        File.WriteAllLines(Path.Combine(directory.FullName, "PREF_trade_2026-12-07.jsonl"),
            events.Select(e => JsonSerializer.Serialize(e, MarketDataJsonContext.HighPerformanceOptions)));
        var checkTime = at.AddSeconds(4);
        var probe = MarketEvent.BboQuote(checkTime, "CLOCK",
            BboQuotePayload.FromUpdate(checkTime, "CLOCK", 1, 1, 2, 1, 1), "test") with
        { ReceivedAtUtc = checkTime };
        var clock = Directory.CreateDirectory(Path.Combine(_dataRoot, "CLOCK"));
        File.WriteAllText(Path.Combine(clock.FullName, "CLOCK_trade_2026-12-07.jsonl"),
            JsonSerializer.Serialize(probe, MarketDataJsonContext.HighPerformanceOptions) + Environment.NewLine);

        var strategy = new ReceiptStrategy();
        var result = await _engine.RunAsync(new BacktestRequest(From: day, To: day, DataRoot: _dataRoot,
            Symbols: ["PREF", "CLOCK"]), strategy);
        strategy.Observed.Should().Equal(25.5m);
        result.TotalEventsProcessed.Should().Be(3);
    }

    [Fact]
    public async Task SealedBacktest_DoesNotAdmitARotationCreatedByStrategyInitialization()
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        var settings = new StorageOptions { RootPath = _dataRoot, Compress = false };
        var policy = new JsonlStoragePolicy(settings);
        var bar = new AggregateBarPayload("PREF", at, at.AddMinutes(1), 25, 26, 24, 25, 1000, 25, 5,
            AggregateTimeframe.Minute, "POLYGON", 0)
        { Feed = "stocks" };
        var original = new MarketEvent(bar.EndTime, "PREF", MarketEventType.AggregateBar,
            bar, Source: "POLYGON", ReceivedAtUtc: at.AddMinutes(1));
        var revised = original with { Payload = bar with { Close = 25.10m, Volume = 1500 }, ReceivedAtUtc = at.AddSeconds(65) };
        var probe = MarketEvent.BboQuote(at.AddSeconds(70), "CLOCK",
            BboQuotePayload.FromUpdate(at.AddSeconds(70), "CLOCK", 20, 2, 21, 2, 1), "ALPACA");
        foreach (var item in new[] { original, probe })
        {
            var name = policy.GetPath(item);
            Directory.CreateDirectory(Path.GetDirectoryName(name)!);
            await File.WriteAllLinesAsync(name, [JsonSerializer.Serialize(item, MarketDataJsonContext.HighPerformanceOptions)]);
        }
        var store = new FileResearchWorkingSetStore(settings);
        var manifest = await store.SealAsync(new("first", ["PREF", "CLOCK"], day, day), "researcher");
        var rotation = Path.ChangeExtension(policy.GetPath(original), ".revision-000001.jsonl");
        var strategy = new ReceiptStrategy
        {
            OnInitialize = () => File.WriteAllLines(rotation, [JsonSerializer.Serialize(revised, MarketDataJsonContext.HighPerformanceOptions)])
        };
        var request = new BacktestRequest(From: day, To: day, DataRoot: _dataRoot,
            Symbols: ["PREF", "CLOCK"])
        { ResearchWorkingSetId = manifest.WorkingSetId };
        var result = await _engine.RunAsync(request, strategy);
        strategy.Observed.Should().Equal(25m);
        result.ResearchWorkingSet!.DatasetIdentity.Should().Be(manifest.DatasetIdentity);
        File.Exists(rotation).Should().BeTrue();
        var rerun = () => _engine.RunAsync(request, new ReceiptStrategy());
        await rerun.Should().ThrowAsync<InvalidOperationException>().WithMessage("*working set*");
    }

    [Fact]
    public async Task StreamingMark_DoesNotExpireNextBarDayOrderBeforeTheFirstExecutableBar()
    {
        var day = new DateOnly(2026, 12, 7);
        WritePriceBasisBarsJsonl("PREF", day, (25, HistoricalPriceBasis.Raw), (26, HistoricalPriceBasis.Raw));
        var at = new DateTimeOffset(2026, 12, 7, 22, 0, 0, TimeSpan.Zero);
        var payload = new AggregateBarPayload("PREF", at, at.AddMinutes(1), 25, 26, 24, 25, 1000, 25, 5,
            AggregateTimeframe.Minute, "POLYGON", 0)
        { Feed = "stocks" };
        var bar = new MarketEvent(payload.EndTime, "PREF", MarketEventType.AggregateBar, payload,
            Source: "POLYGON", ReceivedAtUtc: at.AddSeconds(62));
        await File.WriteAllLinesAsync(Path.Combine(_dataRoot, "PREF", "PREF_aggregate_2026-12-07.jsonl"),
            [JsonSerializer.Serialize(bar, MarketDataJsonContext.HighPerformanceOptions)]);
        var result = await _engine.RunAsync(new BacktestRequest(From: day, To: day.AddDays(1), DataRoot: _dataRoot,
            Symbols: ["PREF"]), new BuyFirstBarStrategy("PREF", 1));
        DateOnly.FromDateTime(result.Fills.Should().ContainSingle().Which.FilledAt.UtcDateTime).Should().Be(day.AddDays(1));
    }

    private sealed class ReceiptStrategy : IBacktestStrategy
    {
        public string Name => "ReceiptClock";
        public List<decimal?> Observed { get; } = [];
        public int PrintCount { get; private set; }
        public Action? OnInitialize { get; init; }
        public void Initialize(IBacktestContext ctx) => OnInitialize?.Invoke();
        public void OnTrade(Trade trade, IBacktestContext ctx) => PrintCount++;
        public void OnQuote(BboQuotePayload quote, IBacktestContext ctx)
        {
            if (quote.Symbol == "CLOCK")
                Observed.Add(ctx.GetLastPrice("PREF"));
        }
        public void OnBar(HistoricalBar bar, IBacktestContext ctx) { }
        public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
        public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
        public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
        public void OnFinished(IBacktestContext ctx) { }
    }

    private void WritePriceBasisBarsJsonl(string symbol, DateOnly from,
        params (decimal Price, HistoricalPriceBasis Basis)[] bars)
    {
        var symbolDir = Path.Combine(_dataRoot, symbol.ToUpperInvariant());
        Directory.CreateDirectory(symbolDir);
        var filePath = Path.Combine(symbolDir, $"{symbol}_bars_{from:yyyy-MM-dd}.jsonl");

        using var writer = new StreamWriter(filePath);
        for (var index = 0; index < bars.Length; index++)
        {
            var (price, basis) = bars[index];
            var bar = new HistoricalBar(symbol, from.AddDays(index), price, price, price, price, 1_000L,
                Source: "test", SequenceNumber: index + 1, PriceBasis: basis);
            var evt = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "test", index + 1);
            writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
        }
    }

    /// <summary>
    /// Writes a single <see cref="HistoricalBar"/> event with the given <paramref name="timestamp"/>
    /// (preserving its UTC offset) to a JSONL file so the engine can read it back.
    /// Used to test date-boundary filtering with non-UTC-offset timestamps.
    /// </summary>
    private void WriteEventJsonl(string symbol, DateTimeOffset timestamp)
    {
        var utcDate = DateOnly.FromDateTime(timestamp.UtcDateTime);
        var symbolDir = Path.Combine(_dataRoot, symbol.ToUpperInvariant());
        Directory.CreateDirectory(symbolDir);
        var filePath = Path.Combine(symbolDir, $"{symbol}_bars_{utcDate:yyyy-MM-dd}.jsonl");

        var bar = new HistoricalBar(
            Symbol: symbol,
            SessionDate: utcDate,
            Open: 100m, High: 105m, Low: 95m, Close: 100m,
            Volume: 1_000_000L,
            Source: "test",
            SequenceNumber: 1L,
            PriceBasis: HistoricalPriceBasis.Raw);

        var evt = MarketEvent.HistoricalBar(timestamp, symbol, bar, "test", 1);
        using var writer = new StreamWriter(filePath);
        writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
    }

    private void WriteFlatEventJsonl(string symbol, DateTimeOffset timestamp)
    {
        WriteEventJsonl(symbol, timestamp);
        var symbolRoot = Path.Combine(_dataRoot, symbol);
        var file = Directory.EnumerateFiles(symbolRoot).Single();
        File.Move(file, Path.Combine(_dataRoot, Path.GetFileName(file)));
        Directory.Delete(symbolRoot);
    }

    /// <summary>
    /// Writes one <see cref="HistoricalBar"/> per day (from → to inclusive) to a JSONL file
    /// in a per-symbol sub-directory, named in the pattern the UniverseDiscovery scanner expects.
    /// </summary>
    private void WriteBarJsonl(string symbol, DateOnly from, DateOnly to, decimal basePrice, decimal dailyGain = 0m,
        string source = "test")
    {
        var symbolDir = Path.Combine(_dataRoot, symbol.ToUpperInvariant());
        Directory.CreateDirectory(symbolDir);
        var filePath = Path.Combine(symbolDir, $"{symbol}_bars_{from:yyyy-MM-dd}.jsonl");

        using var writer = new StreamWriter(filePath);
        var date = from;
        var seq = 1L;
        while (date <= to)
        {
            var open = basePrice + (date.DayNumber - from.DayNumber) * dailyGain;
            var high = open + 5m;
            var low = open - 5m;
            var close = open + dailyGain;

            var bar = new HistoricalBar(
                Symbol: symbol,
                SessionDate: date,
                Open: open,
                High: high,
                Low: low,
                Close: close,
                Volume: 1_000_000L,
                Source: source,
                SequenceNumber: seq++,
                PriceBasis: HistoricalPriceBasis.Raw);

            var ts = bar.ToTimestampUtc();
            var evt = MarketEvent.HistoricalBar(ts, symbol, bar, source, seq);

            writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
            date = date.AddDays(1);
        }
    }

    private void WriteCustomBarJsonl(string symbol, params (DateOnly Date, decimal Open, decimal High, decimal Low, decimal Close, long Volume)[] bars)
    {
        var symbolDir = Path.Combine(_dataRoot, symbol.ToUpperInvariant());
        Directory.CreateDirectory(symbolDir);
        var filePath = Path.Combine(symbolDir, $"{symbol}_bars_{bars[0].Date:yyyy-MM-dd}.jsonl");

        using var writer = new StreamWriter(filePath);
        var seq = 1L;
        foreach (var bar in bars)
        {
            var payload = new HistoricalBar(
                Symbol: symbol,
                SessionDate: bar.Date,
                Open: bar.Open,
                High: bar.High,
                Low: bar.Low,
                Close: bar.Close,
                Volume: bar.Volume,
                Source: "test",
                SequenceNumber: seq++,
                PriceBasis: HistoricalPriceBasis.Raw);

            var ts = payload.ToTimestampUtc();
            var evt = MarketEvent.HistoricalBar(ts, symbol, payload, "test", seq);
            writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
        }
    }
}

// ------------------------------------------------------------------ //
//  Minimal strategy implementations used by the tests above          //
// ------------------------------------------------------------------ //

file sealed class BuyOnInitializeStrategy(string symbol, long quantity) : IBacktestStrategy
{
    public string Name => "BuyOnInitialize";
    public void Initialize(IBacktestContext ctx) => ctx.PlaceMarketOrder(symbol, quantity);
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
    public void OnBar(HistoricalBar bar, IBacktestContext ctx) { }
    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}

file sealed class NoOpStrategy : IBacktestStrategy
{
    public string Name => "NoOp";
    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
    public void OnBar(HistoricalBar bar, IBacktestContext ctx) { }
    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}

file sealed class BarTrackingStrategy : IBacktestStrategy
{
    public string Name => "BarTracker";
    public int BarsReceived { get; private set; }
    public HashSet<string> Symbols { get; } = [];

    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }

    public void OnBar(HistoricalBar bar, IBacktestContext ctx)
    {
        BarsReceived++;
        Symbols.Add(bar.Symbol);
    }

    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}

file sealed class OrderedSymbolCaptureStrategy : IBacktestStrategy
{
    public string Name => "OrderedSymbolCapture";
    public List<string> BarSymbolsInArrivalOrder { get; } = [];

    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
    public void OnBar(HistoricalBar bar, IBacktestContext ctx) => BarSymbolsInArrivalOrder.Add(bar.Symbol);
    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}

/// <summary>Places a single market buy on the very first bar, then does nothing further.</summary>
file sealed class BuyFirstBarStrategy(string symbol, long quantity) : IBacktestStrategy
{
    private bool _bought;

    public string Name => "BuyFirstBar";

    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }

    public void OnBar(HistoricalBar bar, IBacktestContext ctx)
    {
        if (!_bought && bar.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
        {
            ctx.PlaceMarketOrder(symbol, quantity);
            _bought = true;
        }
    }

    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}

/// <summary>Opens two lots on the first two bars and closes one on the third without naming it.</summary>
file sealed class BuyTwiceThenSellStrategy(string symbol) : IBacktestStrategy
{
    private int _bars;

    public string Name => "BuyTwiceThenSell";

    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }

    public void OnBar(HistoricalBar bar, IBacktestContext ctx)
    {
        if (!bar.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
            return;

        _bars++;
        if (_bars <= 2)
            ctx.PlaceMarketOrder(symbol, 5);
        else if (_bars == 3)
            ctx.PlaceMarketOrder(symbol, -5);
    }

    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}

/// <summary>Captures all bars received during the backtest for price assertions.</summary>
file sealed class PriceCapturingStrategy : IBacktestStrategy
{
    public string Name => "PriceCapturing";
    public List<HistoricalBar> ReceivedBars { get; } = [];

    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
    public void OnBar(HistoricalBar bar, IBacktestContext ctx) => ReceivedBars.Add(bar);
    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}

/// <summary>
/// Stub <see cref="ICorporateActionAdjustmentService"/> that divides all bar prices by a
/// configurable split <paramref name="factor"/> and multiplies volume by the same factor.
/// </summary>
file sealed class StubCorporateActionAdjustmentService(decimal factor, Action? onPrepare = null) : ICorporateActionAdjustmentService
{
    public int CallCount { get; private set; }
    public int PrepareCallCount { get; private set; }
    public IReadOnlyList<HistoricalBar> PreparedBars { get; private set; } = [];
    public string? PreparedTicker { get; private set; }
    public DateTimeOffset? PreparedEffectiveThroughUtc { get; private set; }

    public async Task<CorporateActionAdjustmentPlan> PrepareAsync(
        IReadOnlyList<HistoricalBar> bars,
        string ticker,
        DateTimeOffset effectiveThroughUtc,
        CancellationToken ct = default)
    {
        PrepareCallCount++;
        PreparedBars = bars.ToArray();
        PreparedTicker = ticker;
        PreparedEffectiveThroughUtc = effectiveThroughUtc;
        onPrepare?.Invoke();

        var adjusted = await AdjustAsync(bars, ticker, ct);
        return CorporateActionAdjustmentPlan.FromAdjustedBars(
            ticker,
            effectiveThroughUtc,
            bars,
            adjusted);
    }

    public Task<IReadOnlyList<HistoricalBar>> AdjustAsync(
        IReadOnlyList<HistoricalBar> bars,
        string ticker,
        CancellationToken ct = default)
    {
        CallCount++;
        var adjusted = bars
            .Select(b => new HistoricalBar(
                Symbol: b.Symbol,
                SessionDate: b.SessionDate,
                Open: b.Open / factor,
                High: b.High / factor,
                Low: b.Low / factor,
                Close: b.Close / factor,
                Volume: (long)(b.Volume * factor),
                Source: b.Source,
                SequenceNumber: b.SequenceNumber,
                PriceBasis: HistoricalPriceBasis.SplitAdjusted))
            .ToList();
        return Task.FromResult<IReadOnlyList<HistoricalBar>>(adjusted);
    }
}

/// <summary>
/// Places a single short-sell (negative quantity) market order on the very first bar.
/// Used to exercise the engine's fill-rejection path when AllowShortSelling=false.
/// </summary>
file sealed class ShortFirstBarStrategy(string symbol, long quantity) : IBacktestStrategy
{
    private bool _shorted;

    public string Name => "ShortFirstBar";

    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }

    public void OnBar(HistoricalBar bar, IBacktestContext ctx)
    {
        if (!_shorted && bar.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
        {
            ctx.PlaceMarketOrder(symbol, -quantity);   // negative quantity = short sell
            _shorted = true;
        }
    }

    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}

file sealed class BuyFirstBarWithMarketImpactGtcStrategy(string symbol, long quantity,
    TimeInForce duration = TimeInForce.GoodTilCancelled, bool allowPartial = true) : IBacktestStrategy
{
    private bool _submitted;

    public string Name => "BuyFirstBarWithMarketImpactGtc";

    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }

    public void OnBar(HistoricalBar bar, IBacktestContext ctx)
    {
        if (_submitted || !bar.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
            return;

        ctx.PlaceOrder(new OrderRequest(
            Symbol: symbol,
            Quantity: quantity,
            Type: OrderType.Market,
            TimeInForce: duration,
            AllowPartialFills: allowPartial,
            ExecutionModel: ExecutionModel.MarketImpact));
        _submitted = true;
    }

    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}
