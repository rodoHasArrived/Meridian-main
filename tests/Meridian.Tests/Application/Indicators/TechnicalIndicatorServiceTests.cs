using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Models;
using Meridian.Instruments.Indicators;
using Xunit;

namespace Meridian.Tests.Indicators;

/// <summary>
/// Tests for TechnicalIndicatorService.
///
/// Reference: docs/open-source-references.md #25 (Skender.Stock.Indicators)
/// </summary>
public class TechnicalIndicatorServiceTests
{
    [Fact]
    public void UnavailableVolumeStopsCumulativeIndicatorsButPreservesPrices()
    {
        using var service = new TechnicalIndicatorService(new IndicatorConfiguration
        {
            EnabledIndicators = [IndicatorType.VWAP, IndicatorType.OBV, IndicatorType.SMA],
            SmaPeriods = [2]
        });
        var bars = Enumerable.Range(1, 4).Select(day =>
            new HistoricalBar("ABC", new DateOnly(2024, 1, day), day, day, day, day, day == 3 ? 0 : 1)
            { VolumeStatus = day == 3 ? VolumeAvailability.Unavailable : VolumeAvailability.Available });
        var points = service.CalculateHistorical("ABC", bars.Reverse()).DataPoints;
        Assert.Equal(2, points.Count(p => p.IndicatorName == "VWAP"));
        Assert.Equal(2, points.Count(p => p.IndicatorName == "OBV"));
        Assert.Equal(3.5m, points.Last(p => p.IndicatorName == "SMA_2").Value);
    }

    [Fact]
    public void HistoricalVwapUsesEffectiveQuantityIncludingSubunitTrades()
    {
        using var service = new TechnicalIndicatorService(new IndicatorConfiguration
        {
            EnabledIndicators = new HashSet<IndicatorType> { IndicatorType.VWAP }
        });
        static HistoricalBar Bar(int day, decimal price, decimal quantity) =>
            new("ABC", new DateOnly(2024, 1, day), price, price, price, price, (long)quantity, "ibkr")
            { ExactVolume = quantity };

        var bars = new[] { Bar(2, 100m, 0.5m), Bar(3, 110m, 1.25m), Bar(4, 120m, 2.75m) };
        var result = service.CalculateHistorical("ABC", bars);

        Assert.Equal(517.5m, bars.Sum(bar => bar.Notional));
        Assert.Equal(115m, result.DataPoints.Last(point => point.IndicatorName == "VWAP").Value);
    }

    [Fact]
    public void ProcessTrade_WithSingleTrade_ShouldNotProduceSnapshot()
    {
        // Arrange
        var service = new TechnicalIndicatorService();
        var trade = CreateTrade("SPY", 450.25m, 100);

        // Act
        var snapshot = service.ProcessTrade(trade);

        // Assert
        // Single trade is not enough for indicator calculation
        snapshot.Should().BeNull();
    }

    [Fact]
    public void ProcessTrade_WithMultipleTrades_ShouldProduceSnapshot()
    {
        // Arrange
        var service = new TechnicalIndicatorService(new IndicatorConfiguration
        {
            EnabledIndicators = new HashSet<IndicatorType> { IndicatorType.SMA },
            SmaPeriods = new[] { 5 }
        });

        // Simulate multiple days of trades
        for (int day = 0; day < 10; day++)
        {
            var dayStart = DateTimeOffset.UtcNow.AddDays(-10 + day);

            // Simulate a trading day
            for (int i = 0; i < 100; i++)
            {
                var trade = new MarketTradeUpdate(
                    Timestamp: dayStart.AddMinutes(i),
                    Symbol: "SPY",
                    Price: 450m + (day * 0.5m) + (i * 0.01m),
                    Size: 100,
                    Aggressor: i % 2 == 0 ? AggressorSide.Buy : AggressorSide.Sell,
                    SequenceNumber: day * 100 + i,
                    StreamId: "TEST",
                    Venue: "TEST"
                );
                service.ProcessTrade(trade);
            }
        }

        // Act
        var snapshot = service.GetSnapshot("SPY");

        // Assert
        snapshot.Should().NotBeNull();
        snapshot!.Symbol.Should().Be("SPY");
        snapshot.Indicators.Should().ContainKey("LastPrice");
    }

    [Fact]
    public void CalculateHistorical_WithBars_ShouldCalculateAllIndicators()
    {
        // Arrange
        var service = new TechnicalIndicatorService(new IndicatorConfiguration
        {
            EnabledIndicators = new HashSet<IndicatorType>
            {
                IndicatorType.SMA,
                IndicatorType.EMA,
                IndicatorType.RSI,
                IndicatorType.MACD,
                IndicatorType.BollingerBands
            },
            SmaPeriods = new[] { 10, 20 },
            EmaPeriods = new[] { 12, 26 },
            RsiPeriod = 14,
            MacdFastPeriod = 12,
            MacdSlowPeriod = 26,
            MacdSignalPeriod = 9,
            BollingerPeriod = 20
        });

        var bars = GenerateHistoricalBars("SPY", 100);

        // Act
        var result = service.CalculateHistorical("SPY", bars);

        // Assert
        result.Should().NotBeNull();
        result.Symbol.Should().Be("SPY");
        result.DataPoints.Should().NotBeEmpty();

        // Check that various indicators were calculated
        result.DataPoints.Should().Contain(dp => dp.IndicatorName.StartsWith("SMA_"));
        result.DataPoints.Should().Contain(dp => dp.IndicatorName.StartsWith("EMA_"));
        result.DataPoints.Should().Contain(dp => dp.IndicatorName.StartsWith("RSI_"));
        result.DataPoints.Should().Contain(dp => dp.IndicatorName == "MACD");
        result.DataPoints.Should().Contain(dp => dp.IndicatorName == "BB_Upper");
    }

    [Fact]
    public void CalculateHistorical_WithInsufficientBars_ShouldReturnEmptyResult()
    {
        // Arrange
        var service = new TechnicalIndicatorService();
        var bars = GenerateHistoricalBars("SPY", 1); // Only 1 bar

        // Act
        var result = service.CalculateHistorical("SPY", bars);

        // Assert
        result.Should().NotBeNull();
        result.DataPoints.Should().BeEmpty();
    }

    [Fact]
    public void GetAllSnapshots_WithMultipleSymbols_ShouldReturnAllSnapshots()
    {
        // Arrange
        var service = new TechnicalIndicatorService();
        var symbols = new[] { "SPY", "QQQ", "IWM" };

        // Process trades for multiple symbols
        foreach (var symbol in symbols)
        {
            for (int day = 0; day < 10; day++)
            {
                for (int i = 0; i < 10; i++)
                {
                    var trade = CreateTrade(
                        symbol,
                        100m + symbol.GetHashCode() % 100 + day + i * 0.01m,
                        100,
                        DateTimeOffset.UtcNow.AddDays(-10 + day).AddMinutes(i));

                    service.ProcessTrade(trade);
                }
            }
        }

        // Act
        var snapshots = service.GetAllSnapshots();

        // Assert
        snapshots.Should().HaveCount(3);
        snapshots.Keys.Should().Contain("SPY");
        snapshots.Keys.Should().Contain("QQQ");
        snapshots.Keys.Should().Contain("IWM");
    }

    [Fact]
    public void Configuration_ShouldRespectEnabledIndicators()
    {
        // Arrange
        var config = new IndicatorConfiguration
        {
            EnabledIndicators = new HashSet<IndicatorType> { IndicatorType.SMA },
            SmaPeriods = new[] { 10 }
        };
        var service = new TechnicalIndicatorService(config);
        var bars = GenerateHistoricalBars("SPY", 50);

        // Act
        var result = service.CalculateHistorical("SPY", bars);

        // Assert
        result.DataPoints.Should().Contain(dp => dp.IndicatorName == "SMA_10");
        result.DataPoints.Should().NotContain(dp => dp.IndicatorName.StartsWith("RSI_"));
        result.DataPoints.Should().NotContain(dp => dp.IndicatorName == "MACD");
    }

    [Fact]
    public void Dispose_ShouldClearAllState()
    {
        // Arrange
        var service = new TechnicalIndicatorService();
        service.ProcessTrade(CreateTrade("SPY", 450m, 100));

        // Act
        service.Dispose();

        // Assert
        var snapshots = service.GetAllSnapshots();
        snapshots.Should().BeEmpty();
    }

    private static MarketTradeUpdate CreateTrade(string symbol, decimal price, int size, DateTimeOffset? timestamp = null)
    {
        return new MarketTradeUpdate(
            Timestamp: timestamp ?? DateTimeOffset.UtcNow,
            Symbol: symbol,
            Price: price,
            Size: size,
            Aggressor: AggressorSide.Buy,
            SequenceNumber: 1,
            StreamId: "TEST",
            Venue: "TEST"
        );
    }

    private static IEnumerable<HistoricalBar> GenerateHistoricalBars(string symbol, int count)
    {
        var random = new Random(42);
        var basePrice = 100m;

        for (int i = 0; i < count; i++)
        {
            var dayChange = (decimal)(random.NextDouble() - 0.5) * 2m;
            var close = basePrice + dayChange;

            // Ensure high is the maximum and low is the minimum of open and close
            var potentialHigh = basePrice + (decimal)random.NextDouble() * 1m;
            var potentialLow = basePrice - (decimal)random.NextDouble() * 1m;

            var high = Math.Max(basePrice, Math.Max(close, potentialHigh));
            var low = Math.Min(basePrice, Math.Min(close, potentialLow));

            yield return new HistoricalBar(
                Symbol: "TEST",
                SessionDate: DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-count + i)),
                Open: basePrice,
                High: high,
                Low: low,
                Close: close,
                Volume: random.Next(1000000, 100000000),
                SequenceNumber: i
            );

            basePrice = close;
        }
    }

    [Fact]
    public void UnsequencedQuoteReplay_LeavesTheLastDistinctMidpointOnTheSameClockTick()
    {
        using var service = new TechnicalIndicatorService(new IndicatorConfiguration
        {
            EnabledIndicators = [IndicatorType.SMA],
            SmaPeriods = [2]
        });
        var at = new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);
        foreach (var days in new[] { -5, -4, -3, 0 })
            service.ProcessTrade(CreateTrade("PREF", 20m, 100, at.AddDays(days)));
        var first = new MarketQuoteUpdate(at, "PREF", 24m, 100, 26m, 200, Source: "ALPACA")
        {
            Origin = new("sip", QuoteSizeUnit.RoundLots, null, null, null, null, null, null)
        };
        service.ProcessQuote(first)!.Indicators["LastPrice"].Should().Be(25);
        service.ProcessQuote(first with { BidPrice = 25 })!.Indicators["LastPrice"].Should().Be(25.5m);
        service.ProcessQuote(first)!.Indicators["LastPrice"].Should().Be(25.5m);
    }

    [Fact]
    public void ProviderSession_RetainsDecimalVolumeAcrossUtcMidnight_WithoutStaleMidpointOrQuoteBasedClose()
    {
        using var service = new TechnicalIndicatorService(new IndicatorConfiguration
        {
            EnabledIndicators = [IndicatorType.SMA],
            SmaPeriods = [2]
        });
        var open = new DateTimeOffset(2026, 12, 7, 2, 30, 0, TimeSpan.Zero);
        var late = open.AddHours(22);
        var session = new DateOnly(2026, 12, 7);
        service.ProcessTrade(CreateTrade("PREF", 20m, 100, open.AddDays(-4)));
        service.ProcessTrade(CreateTrade("PREF", 22m, 100, open.AddDays(-3)));
        service.ProcessTrade(CreateTrade("PREF", 24m, 1, open) with { SequenceSessionDate = session, ExactSize = .5m });
        var current = service.ProcessTrade(CreateTrade("PREF", 25m, 1, late) with
        { Origin = new("stocks:live", session, "1", "A"), ExactSize = 1.25m });
        current!.Indicators["DayVolume"].Should().Be(1.75m);

        var quote = new MarketQuoteUpdate(late.AddSeconds(1), "PREF", 25m, 100, 27m, 200, 1);
        var priced = service.ProcessQuote(quote)!;
        priced.Indicators["LastPrice"].Should().Be(26m);
        priced.Indicators["SMA_2"].Should().Be(23.50m);
        var withdrawal = quote with { SequenceNumber = 2, AskPrice = 0m, AskSize = 0 };
        service.ProcessQuote(withdrawal)!.Indicators["LastPrice"].Should().Be(25m);
        service.ProcessQuote(quote)!.Indicators["LastPrice"].Should().Be(25m);

        var next = service.ProcessTrade(CreateTrade("PREF", 27m, 1, open.AddDays(1)) with
        { SequenceSessionDate = session.AddDays(1), ExactSize = .75m });
        next!.Indicators["DayVolume"].Should().Be(.75m);
        next.Indicators["SMA_2"].Should().Be(26m);
    }
}
