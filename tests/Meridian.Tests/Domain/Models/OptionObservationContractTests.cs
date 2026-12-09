using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Xunit;

namespace Meridian.Tests;

/// <summary>
/// Guards a one-sided options market and mixed delayed/current observations across stored
/// source-generated JSON, so missing prices and source precision survive replay.
/// </summary>
public sealed class OptionObservationContractTests
{
    private static readonly DateTimeOffset QuoteTime = new(2026, 12, 9, 16, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Scenario_OneSidedOptionMarket_ReplayRetainsMissingPricesAndUnknownValuation(
        bool missingBid, bool missingAsk)
    {
        var quote = CreateQuote(missingBid ? null : 2m, missingAsk ? null : 2.2m);

        var json = JsonSerializer.Serialize(quote, MarketDataJsonContext.Default.OptionQuote);
        var replayed = JsonSerializer.Deserialize(json, MarketDataJsonContext.Default.OptionQuote)!;

        replayed.BidPrice.Should().Be(quote.BidPrice);
        replayed.AskPrice.Should().Be(quote.AskPrice);
        replayed.BidSize.Should().BeNull();
        replayed.AskSize.Should().BeNull();
        replayed.Spread.Should().BeNull();
        replayed.MidPrice.Should().BeNull();
        replayed.NotionalValue.Should().BeNull();
        replayed.UnderlyingPrice.Should().Be(100m);
    }

    [Fact]
    public void Scenario_ExplicitZeroBid_ReplayDoesNotConfuseZeroWithMissing()
    {
        var quote = CreateQuote(0m, 0.1m);

        var json = JsonSerializer.Serialize(quote, MarketDataJsonContext.Default.OptionQuote);
        var replayed = JsonSerializer.Deserialize(json, MarketDataJsonContext.Default.OptionQuote)!;

        replayed.BidPrice.Should().Be(0m);
        replayed.Spread.Should().Be(0.1m);
        replayed.MidPrice.Should().BeNull();
        replayed.NotionalValue.Should().BeNull();
    }

    [Fact]
    public void Scenario_DelayedUnderlyingAndCurrentQuote_ReplayRetainsSeparateTimesAndExactNanoseconds()
    {
        var quote = CreateQuote(2m, 2.2m) with
        {
            Observation = new OptionObservationProvenance(
                RetrievedAt: QuoteTime.AddSeconds(1),
                Quote: new OptionComponentObservation(QuoteTime, 1796832000000000123L, "REAL-TIME"),
                Trade: new OptionComponentObservation(QuoteTime.AddSeconds(-3), 1796831997000000000L, "REAL-TIME"),
                Underlying: new OptionComponentObservation(QuoteTime.AddMinutes(-15), 1796831100000000000L, "DELAYED"),
                DailyBar: new OptionComponentObservation(QuoteTime.AddDays(-1), null, null),
                DailyClose: 1.9m,
                PreviousClose: 1.8m,
                RequestId: "synthetic-options-observation")
        };

        var json = JsonSerializer.Serialize(quote, MarketDataJsonContext.Default.OptionQuote);
        var replayed = JsonSerializer.Deserialize(json, MarketDataJsonContext.Default.OptionQuote)!;

        replayed.Observation.Should().Be(quote.Observation);
        replayed.Observation!.Quote!.ObservedAt.Should().Be(QuoteTime);
        replayed.Observation.Underlying!.ObservedAt.Should().Be(QuoteTime.AddMinutes(-15));
        replayed.Observation.Underlying.Timeframe.Should().Be("DELAYED");
        replayed.Observation.OpenInterestSession.Should().BeNull();
        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("observation").GetProperty("quote")
            .GetProperty("unixNanoseconds").GetString().Should().Be("1796832000000000123");
    }

    private static OptionQuote CreateQuote(decimal? bid, decimal? ask) => new(
        QuoteTime,
        "O:XYZ270115C00105000",
        new OptionContractSpec("XYZ", 105m, new DateOnly(2027, 1, 15), OptionRight.Call),
        bid, null, ask, null, 100m,
        Source: "polygon");
}
