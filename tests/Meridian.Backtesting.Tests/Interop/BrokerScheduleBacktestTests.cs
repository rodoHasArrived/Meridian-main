using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Interop;
using Meridian.Backtesting.Portfolio.BrokerFees;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Backtesting.Tests.Interop;

/// <summary>
/// Broker fee schedules ported from LEAN, selected by a backtest request and applied by the native
/// engine. Expected fees are computed here from each schedule's published rule, not by calling it.
/// </summary>
public sealed class BrokerScheduleBacktestTests : IDisposable
{
    private const string Symbol = "PENNY";
    private static readonly DateOnly Day1 = new(2024, 1, 2);
    private static readonly DateOnly Day5 = new(2024, 1, 8);
    private readonly string _dataRoot;
    private readonly BacktestEngine _engine;

    public BrokerScheduleBacktestTests()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-broker-schedule-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataRoot);
        _engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions()));
        WriteBars();
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    // ------------------------------------------------------------ Newly ported LEAN schedules

    [Theory]
    [InlineData("lean.wolverine", 1_000, 5.00)]   // WolverineFeeModel default 0.005/share
    [InlineData("lean.axos", 1_000, 3.50)]        // AxosFeeModel default 0.0035/share
    [InlineData("lean.rbi", 250, 1.25)]           // RBIFeeModel default 0.005/share
    [InlineData("lean.td-ameritrade", 1_000, 0)]  // TDAmeritradeFeeModel: equities free
    [InlineData("lean.exante.us", 150, 3.00)]     // ExanteFeeModel: US equities 0.02/share
    public void UsEquitySchedules_ChargeTheirLeanDefaultRate(string scheduleId, int shares, double expected)
    {
        var outcome = BrokerFeeScheduleCatalog.Find(scheduleId)!.Quote(Equity(shares, 37.25m));

        outcome.Should().BeEquivalentTo(new { Amount = (decimal)expected, Currency = "USD", IsSupported = true });
        outcome.ScheduleVersion.Should().Be("lean-8d37eb82315f");
    }

    [Fact]
    public void PerShareSchedules_PortOnlyTheUsEquityReading()
    {
        var wolverine = LeanPerShareUsEquityFeeSchedule.Wolverine();

        wolverine.Quote(Equity(100, 10m) with { InstrumentClass = FeeInstrumentClass.EquityOption }).IsSupported.Should().BeFalse();
        wolverine.Quote(Equity(100, 10m) with { Market = "india", QuoteCurrency = "INR" }).IsSupported.Should().BeFalse();
        wolverine.Quote(Equity(100, 10m) with { QuoteCurrency = "CAD" }).IsSupported.Should().BeFalse();
    }

    [Fact]
    public void TdAmeritrade_ChargesOptionContractsAndRefusesWhatLeanThrowsOn()
    {
        var schedule = new TdAmeritradeFeeSchedule();

        schedule.Quote(Equity(10, 2.40m) with { InstrumentClass = FeeInstrumentClass.EquityOption }).Amount.Should().Be(6.50m);
        schedule.Quote(Equity(10, 2.40m) with { InstrumentClass = FeeInstrumentClass.IndexOption, Underlying = "SPX" })
            .UnsupportedReason.Should().Contain("IndexOption");
        schedule.Quote(Equity(10, 2.40m) with { InstrumentClass = FeeInstrumentClass.Future }).IsSupported.Should().BeFalse();
    }

    [Fact]
    public void Exante_ChargesUsOptionsPerContractAndFuturesPerOrder_AndRefusesUnportedBranches()
    {
        var schedule = new ExanteUsFeeSchedule();

        schedule.Quote(Equity(3, 1.10m) with { InstrumentClass = FeeInstrumentClass.EquityOption }).Amount.Should().Be(4.50m);
        schedule.Quote(Equity(3, 1.10m) with { InstrumentClass = FeeInstrumentClass.IndexOption, Underlying = "SPX" }).Amount.Should().Be(4.50m);
        schedule.Quote(Equity(5, 4_500m) with { InstrumentClass = FeeInstrumentClass.Future, ContractMultiplier = 50m }).Amount.Should().Be(1.50m,
            "LEAN charges Exante futures 1.5 per order whatever the quantity");
        schedule.Quote(Equity(100, 10m) with { Market = "germany", QuoteCurrency = "EUR" }).IsSupported.Should().BeFalse(
            "LEAN prices non-US equities on Order.Price, which is not the fill price of a market order");
        schedule.Quote(Equity(10_000, 1.08m) with { InstrumentClass = FeeInstrumentClass.Forex, BaseCurrency = "EUR" }).IsSupported.Should().BeFalse();
    }

    [Fact]
    public void Catalog_RecordsTheNewerLeanCommitForTheBatchSixPorts()
    {
        var component = ExternalComponentCatalog.All.Single(c => c.Id == "quantconnect.lean.us-equity-fee-models");

        component.UpstreamCommit.Should().Be("8d37eb82315f2c806a82cf467a72e335c78bdda8");
        component.License.Should().Be("Apache-2.0");
        component.Mechanism.Should().Be(ExternalIntegrationMechanism.SelectiveSourcePort);
        LeanPerShareUsEquityFeeSchedule.Axos().Provenance.UpstreamPath.Should().Be("Common/Orders/Fees/AxosFeeModel.cs");
    }

    // ------------------------------------------------------------ Selection and refusal

    [Fact]
    public void Resolve_ReturnsNoScheduleForOtherCommissionKinds()
        => BrokerFeeScheduleSelection.Resolve(Request(BacktestCommissionKind.PerShare)).Should().BeNull();

    [Fact]
    public void Resolve_RefusesAnUnknownSchedule()
    {
        var act = () => BrokerFeeScheduleSelection.Resolve(Request() with
        {
            CommissionScheduleId = "lean.not-a-broker",
            CommissionScheduleVersion = "lean-8d37eb82315f"
        });

        act.Should().Throw<InvalidOperationException>().WithMessage("*Unknown broker fee schedule 'lean.not-a-broker'*lean.interactive-brokers.fixed*");
    }

    [Fact]
    public void Resolve_RefusesAVersionThisHostDoesNotCarry()
    {
        var act = () => BrokerFeeScheduleSelection.Resolve(Request() with
        {
            CommissionScheduleId = "lean.interactive-brokers.fixed",
            CommissionScheduleVersion = "lean-000000000000"
        });

        act.Should().Throw<InvalidOperationException>().WithMessage("*pinned to version 'lean-000000000000'*not comparable*");
    }

    [Fact]
    public void Resolve_RefusesAnotherSpellingOfTheId_SoOneScheduleHasOneRunIdentity()
    {
        var pinned = BrokerFeeScheduleSelection.Pin(Request(BacktestCommissionKind.Free), "lean.axos");
        var act = () => BrokerFeeScheduleSelection.Resolve(pinned with { CommissionScheduleId = "LEAN.AXOS" });

        act.Should().Throw<InvalidOperationException>().WithMessage("*must be named exactly as 'lean.axos'*");
    }

    [Theory]
    [InlineData("lean.public.crypto")]
    [InlineData("lean.binance.spot-tier1")]
    public void Resolve_RefusesSchedulesThatCannotPriceUsEquities(string scheduleId)
    {
        var schedule = BrokerFeeScheduleCatalog.Find(scheduleId)!;
        var act = () => BrokerFeeScheduleSelection.Resolve(BrokerFeeScheduleSelection.Pin(Request(), schedule.Id));

        act.Should().Throw<InvalidOperationException>().WithMessage("*cannot be used in a native backtest*US equities*");
    }

    [Fact]
    public void Catalog_ListsEveryScheduleWithAReadiness_AndCryptoSchedulesAreQuotesOnly()
    {
        var readiness = BrokerFeeScheduleCatalog.All.ToDictionary(s => s.Id, s => BrokerFeeScheduleSelection.EquityRefusal(s) is null);

        readiness.Where(pair => pair.Value).Select(pair => pair.Key).Should().Contain(
            ["lean.interactive-brokers.fixed", "lean.wolverine", "lean.axos", "lean.rbi", "lean.td-ameritrade", "lean.exante.us"]);
        BrokerFeeScheduleCatalog.All.Where(s => s.Id.Contains("crypto", StringComparison.Ordinal) || s.Id.Contains("binance", StringComparison.Ordinal))
            .Should().NotBeEmpty().And.OnlyContain(s => !readiness[s.Id]);
    }

    [Theory]
    [InlineData(BacktestCommissionKind.BrokerSchedule, null, "v1", "Choose a broker fee schedule.")]
    [InlineData(BacktestCommissionKind.BrokerSchedule, "lean.axos", null, "Pin the broker fee schedule version.")]
    [InlineData(BacktestCommissionKind.PerShare, "lean.axos", "v1", "applies only to the BrokerSchedule commission kind")]
    [InlineData(BacktestCommissionKind.BrokerSchedule, " lean.axos", "v1", "surrounding spaces")]
    public void RequestShape_IsCheckedWithoutTheCatalog(BacktestCommissionKind kind, string? id, string? version, string problem)
    {
        var request = Request(kind) with { CommissionScheduleId = id, CommissionScheduleVersion = version };

        request.ValidateCommissionSchedule().Should().Contain(p => p.Contains(problem, StringComparison.Ordinal));
        var act = () => BrokerFeeScheduleSelection.Resolve(request);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void RequireShareLots_RefusesFundUnitsAndFaceValueBonds()
    {
        var schedule = new InteractiveBrokersFixedFeeSchedule();
        var conventions = new Dictionary<string, (SecurityLotUnitKind, decimal)>(StringComparer.OrdinalIgnoreCase)
        {
            ["SPY"] = (SecurityLotUnitKind.Shares, 1m),
            ["VFIAX"] = (SecurityLotUnitKind.Units, 1m),
            ["T-2034"] = (SecurityLotUnitKind.FaceValue, 1m)
        };

        var act = () => BrokerFeeScheduleSelection.RequireShareLots(schedule, conventions);

        act.Should().Throw<NotSupportedException>().WithMessage("*T-2034 (FaceValue), VFIAX (Units)*");
        BrokerFeeScheduleSelection.RequireShareLots(schedule,
            new Dictionary<string, (SecurityLotUnitKind, decimal)> { ["SPY"] = (SecurityLotUnitKind.Shares, 1m) });
    }

    // ------------------------------------------------------------ Run identity

    [Fact]
    public void RealismFingerprint_ChangesWithTheScheduleVersion_AndLegacyFingerprintsAreUnchanged()
    {
        var legacy = Request(BacktestCommissionKind.PerShare).ToRealismDescriptor().ToCanonicalString();
        var pinned = BrokerFeeScheduleSelection.Pin(Request(), "lean.interactive-brokers.fixed");
        var repinned = pinned with { CommissionScheduleVersion = "lean-ffffffffffff" };
        var otherBroker = BrokerFeeScheduleSelection.Pin(Request(), "lean.wolverine");

        legacy.Should().NotContain("CommissionSchedule");
        var canonical = pinned.ToRealismDescriptor().ToCanonicalString();
        canonical.Should().Contain("CommissionKind=BrokerSchedule|")
            .And.Contain("CommissionScheduleId=lean.interactive-brokers.fixed|")
            .And.Contain($"CommissionScheduleVersion={new InteractiveBrokersFixedFeeSchedule().Version}|");
        repinned.ToRealismDescriptor().ToCanonicalString().Should().NotBe(canonical);
        otherBroker.ToRealismDescriptor().ToCanonicalString().Should().NotBe(canonical);
    }

    [Fact]
    public void CostAndFillSettings_CarryThePinnedScheduleOntoARequest()
    {
        var pinned = BrokerFeeScheduleSelection.Pin(Request(), "lean.axos");
        var settings = CostAndFillSettings.FromRequest(pinned);

        settings.Validate().Should().BeEmpty();
        settings.ApplyTo(Request(BacktestCommissionKind.PerShare)).Should().Match<BacktestRequest>(r =>
            r.CommissionKind == BacktestCommissionKind.BrokerSchedule
            && r.CommissionScheduleId == "lean.axos"
            && r.CommissionScheduleVersion == pinned.CommissionScheduleVersion);
        (settings with { CommissionScheduleVersion = null }).Validate().Should().Contain("Pin the broker fee schedule version.");
    }

    // ------------------------------------------------------------ Native engine, end to end

    [Fact]
    public async Task IbkrFixed_InANativeRun_AppliesTheOnePercentCapBelowTheDollarMinimum()
    {
        // Buy 100 on day 1 and sell 100 on day 3; next-bar midpoint fills at 0.50 (day 2) and 0.60 (day 4).
        // IBKR fixed: max(100 x 0.005, 1.00) = 1.00, capped at 1% of trade value: 0.50 and 0.60.
        // The request-default per-share model would charge its 1.00 minimum on both fills.
        var result = await _engine.RunAsync(
            BrokerFeeScheduleSelection.Pin(Request(), "lean.interactive-brokers.fixed"), new RoundTripStrategy());

        result.Fills.Select(f => (f.FilledQuantity, f.FillPrice, f.Commission))
            .Should().Equal((100L, 0.50m, 0.50m), (-100L, 0.60m, 0.60m));
        result.Snapshots[^1].Cash.Should().Be(100_000m - 50.00m - 0.50m + 60.00m - 0.60m);
        result.Request.CommissionScheduleVersion.Should().Be(new InteractiveBrokersFixedFeeSchedule().Version);
        result.Request.ToRealismDescriptor().CommissionScheduleId.Should().Be("lean.interactive-brokers.fixed");
    }

    [Fact]
    public async Task Axos_InANativeRun_ChargesItsPerShareRateWithNoMinimum()
    {
        var result = await _engine.RunAsync(BrokerFeeScheduleSelection.Pin(Request(), "lean.axos"), new RoundTripStrategy());

        result.Fills.Select(f => f.Commission).Should().Equal(0.35m, 0.35m);
        result.Snapshots[^1].Cash.Should().Be(100_000m - 50.00m - 0.35m + 60.00m - 0.35m);
    }

    [Fact]
    public async Task ARunPinnedToAnotherScheduleVersion_IsRefusedBeforeReplay()
    {
        var request = BrokerFeeScheduleSelection.Pin(Request(), "lean.axos") with { CommissionScheduleVersion = "lean-0ab297a8e6fe" };
        var strategy = new RoundTripStrategy();

        var act = () => _engine.RunAsync(request, strategy);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*pinned to version 'lean-0ab297a8e6fe'*");
        strategy.BarsSeen.Should().Be(0, "the refusal happens before any market data reaches the strategy");
    }

    private BacktestRequest Request(BacktestCommissionKind kind = BacktestCommissionKind.BrokerSchedule) =>
        new(Day1, Day5, Symbols: [Symbol], DataRoot: _dataRoot,
            DefaultExecutionModel: ExecutionModel.BarMidpoint, SlippageBasisPoints: 0m,
            CommissionKind: kind, AdjustForCorporateActions: false,
            AnnualMarginRate: 0, AnnualShortRebateRate: 0)
        {
            ApplyStoredCorporateActions = false
        };

    private static BrokerFeeRequest Equity(decimal shares, decimal price)
        => new(FeeInstrumentClass.Equity, "usa", FeeOrderSide.Buy, shares, price, "USD");

    private void WriteBars()
    {
        // Day 2 midpoint 0.50 and day 4 midpoint 0.60; the other days never fill an order.
        (DateOnly Date, decimal Open, decimal Close)[] bars =
        [
            (Day1, 0.45m, 0.47m),
            (Day1.AddDays(1), 0.48m, 0.52m),
            (Day1.AddDays(2), 0.55m, 0.57m),
            (Day1.AddDays(3), 0.58m, 0.62m),
            (Day5, 0.61m, 0.63m)
        ];
        var symbolDir = Path.Combine(_dataRoot, Symbol);
        Directory.CreateDirectory(symbolDir);
        using var writer = new StreamWriter(Path.Combine(symbolDir, $"{Symbol}_bars_{Day1:yyyy-MM-dd}.jsonl"));
        var sequence = 1L;
        foreach (var (date, open, close) in bars)
        {
            var bar = new HistoricalBar(Symbol, date, open, Math.Max(open, close), Math.Min(open, close), close, 1_000_000,
                "test", SequenceNumber: sequence, PriceBasis: HistoricalPriceBasis.Raw);
            var evt = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), Symbol, bar, "test", sequence++);
            writer.WriteLine(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
        }
    }

    private sealed class RoundTripStrategy : BacktestStrategyBase
    {
        public int BarsSeen { get; private set; }

        public override string Name => "broker-schedule-round-trip";

        public override void OnBar(HistoricalBar bar, IBacktestContext ctx)
        {
            BarsSeen++;
            if (bar.SessionDate == Day1)
                ctx.PlaceMarketOrder(Symbol, 100);
            else if (bar.SessionDate == Day1.AddDays(2))
                ctx.PlaceMarketOrder(Symbol, -100);
        }
    }
}
