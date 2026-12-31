#if IBAPI_SMOKE
using System.Globalization;
using IBApi;
using Meridian.Contracts.Configuration;
using Meridian.Domain.Collectors;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using System.Text.Json;
using Meridian.ProviderSdk;
using Meridian.Contracts.Domain.Models;
using Kind = Meridian.ProviderSdk.HistoricalMeasurement;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed class IBHistoricalMeasurementTests : IDisposable
{
    private static readonly DateTimeOffset End = new(2024, 3, 1, 18, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _clock = new(End);
    private readonly EnhancedIBConnectionManager _manager;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(15));

    public IBHistoricalMeasurementTests()
    {
        var publisher = new TestMarketEventPublisher();
        _manager = new(new IBCallbackRouter(new MarketDepthCollector(publisher),
            new TradeDataCollector(publisher, null)), enableHeartbeat: false)
        {
            HistoricalAdmission = new(_clock)
        };
    }

    private static readonly DateOnly Day = new(2024, 3, 1);
    private static readonly SymbolConfig Stock = new("XYZ");
    private static readonly SymbolConfig Crypto = new("BTC", SecurityType: "CRYPTO", Exchange: "PAXOS");
    private static readonly SymbolConfig Bond = new("TEST", SecurityType: "BOND", ConId: 123);

    private static Bar Row(double value = 5.25, decimal volume = -1m, string time = "20240301") =>
        new() { Time = time, Open = value, Low = value, High = value, Close = value, Volume = volume };

    private void Respond(int id, params Bar[] rows)
    {
        foreach (var row in rows)
            _manager.historicalData(id, row);
        _manager.historicalDataEnd(id, "", "");
    }

    private async Task<HistoricalObservation> Daily(HistoricalMeasurementRequest request, Action<EClientSocket.HistoryRequest> send)
    {
        await _manager.ConnectAsync(_timeout.Token);
        using IHistoricalDataProvider provider = new IBHistoricalDataProvider(_manager) { Clock = _clock };
        _manager.SmokeSocket.OnHistoryRequest = send;
        return Assert.Single(await provider.GetDailyMeasurementsAsync(request, Day, Day, _timeout.Token));
    }

    [Fact]
    public void MetadataDescribesOnlyAdmittedMeasurements()
    {
        using var provider = new IBHistoricalDataProvider(_manager);
        var routes = ((IProviderMetadata)provider).ProviderCapabilities.HistoricalMeasurements;
        Assert.Equal(13, routes.Select(r => r.ProviderField).Distinct().Count());
        Assert.Equal(4, routes.Count(r => r.SupportsIntraday));
        Assert.All(routes.Where(r => r.SupportsIntraday), r => Assert.Equal(HistoricalMeasurementUnit.QuoteCurrency, r.Unit));
        Assert.Empty(ProviderCapabilities.BackfillBarsOnly.HistoricalMeasurements);
    }

    [Theory]
    [InlineData(Kind.Bid, "BID", typeof(HistoricalQuoteRange))]
    [InlineData(Kind.Ask, "ASK", typeof(HistoricalQuoteRange))]
    [InlineData(Kind.Midpoint, "MIDPOINT", typeof(HistoricalQuoteRange))]
    [InlineData(Kind.HistoricalVolatility, "HISTORICAL_VOLATILITY", typeof(HistoricalVolatility))]
    [InlineData(Kind.OptionImpliedVolatility, "OPTION_IMPLIED_VOLATILITY", typeof(HistoricalVolatility))]
    [InlineData(Kind.BorrowFeeRate, "FEE_RATE", typeof(HistoricalBorrowFee))]
    public async Task NonTradesNeverGainQuantity(Kind kind, string field, Type expected)
    {
        var result = await Daily(new(Stock, kind, RegularHours: true), r =>
        {
            Assert.Equal(field, r.Measurement);
            Assert.Equal("1 day", r.Size);
            Assert.Empty(r.End);
            Assert.Equal(1, r.RegularHours);
            Respond(r.Id, Row(), Row(volume: 4242));
        });
        Assert.IsType(expected, result);
        Assert.Equal(kind, result.Context.Measurement);
        Assert.Null(result.TradedQuantity);
        Assert.Equal(VolumeAvailability.NotApplicable, result.VolumeStatus);
        Assert.Equal(Day, result.Context.SessionDate);
        var evidence = result.Context.Provenance;
        Assert.Equal(Meridian.Contracts.Operations.DataProvenance.Simulated, evidence.DataProvenance);
        Assert.Contains(field, evidence.RequestOrSubscriptionDescriptor);
        Assert.Equal(End, evidence.ReceiptTimestamp);
        Assert.Equal(result, JsonSerializer.Deserialize<HistoricalObservation>(JsonSerializer.Serialize(result)));
    }

    [Theory]
    [InlineData(Kind.LastYield, "YIELD_LAST", 5.25)]
    [InlineData(Kind.BidYield, "YIELD_BID", -0.25)]
    [InlineData(Kind.AskYield, "YIELD_ASK", 0)]
    public async Task CorporateYieldPreservesScaleAndSign(Kind kind, string field, double value)
    {
        var result = await Daily(new(Bond, kind, CorporateBond: true), r =>
        {
            Assert.Equal(field, r.Measurement);
            Assert.Equal(123, r.Contract.ConId);
            Respond(r.Id, Row(value));
        });
        Assert.Equal((decimal)value, Assert.IsType<HistoricalBondYield>(result).Yield.Close);
        Assert.Equal(HistoricalMeasurementUnit.NativeYield, result.Context.Unit);
        Assert.Null(result.TradedQuantity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CombinedSidesUseAveragesAndIndependentExtrema(bool yield)
    {
        var row = Row();
        row.Open = yield ? 6 : 4;
        row.Low = row.Open - 0.25;
        row.High = 5.5;
        var result = await Daily(new(yield ? Bond : Stock, yield ? Kind.BidAskYield : Kind.BidAsk, CorporateBond: yield),
            r =>
            {
                Assert.Equal(yield ? "YIELD_BID_ASK" : "BID_ASK", r.Measurement);
                Respond(r.Id, row);
            });
        var sides = Assert.IsType<HistoricalTwoSidedRange>(result);
        Assert.Equal((decimal)row.Open, sides.AverageBid);
        Assert.Equal((decimal)row.Low, sides.MinimumBid);
        Assert.Equal(5.5m, sides.MaximumAsk);
        Assert.Equal(5.25m, sides.AverageAsk);
        Assert.Null(result.TradedQuantity);
    }

    [Fact]
    public async Task CryptoAggregateKeepsExactQuantity()
    {
        var result = await Daily(new(Crypto, Kind.AggregateTrades), r =>
        {
            Assert.Equal("AGGTRADES", r.Measurement);
            Assert.Equal("PAXOS", r.Contract.Exchange);
            Respond(r.Id, Row(110, 1.25m));
        });
        Assert.Equal(137.50m, Assert.IsType<HistoricalAggregateTrades>(result).Prices.Close * result.TradedQuantity);
        Assert.Equal(VolumeAvailability.Available, result.VolumeStatus);
    }

    [Fact]
    public async Task ScheduleUsesReferenceDateAndLocalZoneOvernight()
    {
        var result = await Daily(new(Stock, Kind.TradingSchedule), r =>
        {
            Assert.Equal("SCHEDULE", r.Measurement);
            Assert.Equal(1, r.Format);
            _manager.historicalSchedule(r.Id, "20240229-00:00:00", "20240301-23:59:59", "America/New_York",
                [new("20240229-18:00:00", "20240301-16:00:00", "20240301")]);
        });
        var session = Assert.IsType<HistoricalTradingSession>(result);
        Assert.Equal(Day, session.Context.SessionDate);
        Assert.Equal(TimeSpan.FromHours(-5), session.Start.Offset);
        Assert.Equal(TimeSpan.FromHours(22), session.End - session.Start);
        Assert.Null(session.TradedQuantity);
    }

    [Theory]
    [InlineData("20231105-01:30:00", "20240301-16:00:00")]
    [InlineData("20240301-16:00:00", "20240301-12:00:00")]
    [InlineData("20240301-09:30:00", "20240302-01:00:00")]
    [InlineData("20240228-09:30:00", "20240228-16:00:00")]
    public async Task InvalidScheduleTimeFailsClosed(string start, string end)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Daily(new(Stock, Kind.TradingSchedule), r =>
            _manager.historicalSchedule(r.Id, "20231101-00:00:00", "20240301-23:59:59", "America/New_York",
                [new(start, end, "20240301")])));
    }

    [Fact]
    public async Task UnsupportedRoutesFailBeforeAdmission()
    {
        using IHistoricalDataProvider provider = new IBHistoricalDataProvider(_manager);
        HistoricalMeasurementRequest[] invalid =
        [
            new(Stock, Kind.Unknown), new(Stock, Kind.LastYield), new(Bond, Kind.LastYield),
            new(Bond with { ConId = null }, Kind.LastYield, CorporateBond: true),
            new(Bond with { SecurityType = "GOVT" }, Kind.LastYield, CorporateBond: true),
            new(Stock, Kind.AggregateTrades), new(Crypto, Kind.BorrowFeeRate),
            new(Stock with { SecurityType = "OPT" }, Kind.OptionImpliedVolatility)
        ];
        foreach (var request in invalid)
            await Assert.ThrowsAsync<NotSupportedException>(() => provider.GetDailyMeasurementsAsync(request, Day, Day));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            provider.GetIntradayMeasurementsAsync(new(Stock, Kind.TradingSchedule), End.AddHours(-1), End, "1 min"));
        Assert.Equal(0, ((IBHistoricalDataProvider)provider).GetRateLimitInfo().RequestsMade);
    }

    [Theory]
    [InlineData(Kind.Bid, double.NaN)]
    [InlineData(Kind.Ask, double.MaxValue)]
    [InlineData(Kind.HistoricalVolatility, -0.01)]
    [InlineData(Kind.AggregateTrades, 100)]
    public async Task InvalidValuesAndMissingTradeVolumeFailClosed(Kind kind, double value)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Daily(new(kind == Kind.AggregateTrades ? Crypto : Stock, kind),
            r => Respond(r.Id, Row(value))));
    }

    [Theory]
    [InlineData(Kind.Bid)]
    [InlineData(Kind.TradingSchedule)]
    public async Task WrongCallbackFailsClosed(Kind kind)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Daily(new(Stock, kind), r =>
        {
            if (kind == Kind.Bid)
                _manager.historicalSchedule(r.Id, "", "", "UTC", []);
            else
                Respond(r.Id, Row());
        }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task FxMidpointReconcilesBoundariesAndRequiresProgress(int mode)
    {
        await _manager.ConnectAsync(_timeout.Token);
        using var provider = new IBHistoricalDataProvider(_manager) { Clock = _clock };
        var sent = 0;
        var boundary = End.AddDays(-1).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var older = End.AddHours(-25).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        _manager.SmokeSocket.OnHistoryRequest = r =>
        {
            Assert.Equal("MIDPOINT", r.Measurement);
            Assert.Equal("CASH", r.Contract.SecType);
            Assert.Equal(2, r.Format);
            if (++sent == 1 || mode == 1)
                Respond(r.Id, Row(1.25, time: boundary));
            else
                Respond(r.Id, Row(mode == 2 ? 1.26 : 1.25, time: boundary), Row(1.24, time: older));
        };
        var fx = new SymbolConfig("EUR", SecurityType: "CASH", Exchange: "IDEALPRO");
        var task = provider.GetIntradayMeasurementsAsync(new(fx, Kind.Midpoint), End.AddHours(-42), End, "1 min", _timeout.Token);
        if (mode == 0)
        {
            var rows = await task;
            Assert.Equal(2, rows.Count);
            Assert.Equal(1.24m, Assert.IsType<HistoricalQuoteRange>(rows[0]).Quote.Close);
            Assert.Null(rows[0].Context.SessionDate);
        }
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => task);
        Assert.Equal(2, sent);
    }

    [Fact]
    public async Task CancelledScheduleCannotReturnLateEvidence()
    {
        await _manager.ConnectAsync(_timeout.Token);
        using var provider = new IBHistoricalDataProvider(_manager) { Clock = _clock };
        using var cancel = new CancellationTokenSource();
        var id = 0;
        _manager.SmokeSocket.OnHistoryRequest = r => id = r.Id;
        var result = provider.GetDailyMeasurementsAsync(new(Stock, Kind.TradingSchedule), Day, Day, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result.WaitAsync(_timeout.Token));
        Assert.True(id > 0);
        _manager.historicalSchedule(id, "", "", "UTC", []);
    }

    public void Dispose()
    {
        _manager.Dispose();
        _timeout.Dispose();
    }
}
#endif
