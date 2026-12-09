using FluentAssertions;
using Meridian.Core.Exceptions;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class PolygonOptionsChainProviderTests
{
    [Fact]
    public async Task GetChainSnapshotAsync_RealTimeOptionAndDelayedUnderlying_RetainsSeparateSourceTimesAndFreshness()
    {
        using var handler = ChainHandler(Reference(), Snapshot());
        using var http = new HttpClient(handler);

        var chain = await CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);

        chain.Should().NotBeNull();
        var quote = chain!.Calls.Should().ContainSingle().Which;
        quote.Symbol.Should().Be(NativeTicker(), "the identity comes from details.ticker without a top-level ticker");
        quote.Timestamp.Should().Be(AtNanoseconds(QuoteNanos));
        chain.Timestamp.Should().Be(AtNanoseconds(QuoteNanos));
        quote.Observation.Should().NotBeNull();
        var evidence = quote.Observation!;
        evidence.RetrievedAt.Should().Be(RetrievedAt);
        evidence.Quote!.ObservedAt.Should().Be(AtNanoseconds(QuoteNanos));
        evidence.Quote.UnixNanoseconds.Should().Be(QuoteNanos, "100 ns DateTime ticks cannot retain every provider nanosecond");
        evidence.Quote.Timeframe.Should().Be("REAL-TIME");
        evidence.Trade!.ObservedAt.Should().Be(AtNanoseconds(TradeNanos));
        evidence.Trade.UnixNanoseconds.Should().Be(TradeNanos);
        evidence.Trade.Timeframe.Should().Be("REAL-TIME");
        evidence.Underlying!.ObservedAt.Should().Be(AtNanoseconds(UnderlyingNanos));
        evidence.Underlying.UnixNanoseconds.Should().Be(UnderlyingNanos);
        evidence.Underlying.Timeframe.Should().Be("DELAYED");
        evidence.DailyBar!.ObservedAt.Should().Be(AtNanoseconds(DayNanos));
        evidence.DailyClose.Should().Be(5.4m);
        evidence.PreviousClose.Should().Be(5.1m);
        evidence.OpenInterestSession.Should().BeNull("the wire response does not identify its reporting date");
        quote.LastPrice.Should().Be(5.5m, "last_trade.price, daily close and previous close have different meanings");
        chain.Observation!.Underlying!.Timeframe.Should().Be("DELAYED");
        chain.Observation.RetrievedAt.Should().Be(RetrievedAt);
    }

    [Theory]
    [InlineData("bid", "bid_size")]
    [InlineData("ask", "ask_size")]
    public async Task GetChainSnapshotAsync_OneSidedMarket_PreservesMissingSideWithoutManufacturingAMidPrice(string price, string size)
    {
        var snapshot = Snapshot();
        snapshot["last_quote"]!.AsObject().Remove(price);
        snapshot["last_quote"]!.AsObject().Remove(size);
        using var handler = ChainHandler(Reference(), snapshot);
        using var http = new HttpClient(handler);

        var chain = await CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);

        var quote = chain!.Calls.Should().ContainSingle().Which;
        if (price == "bid")
        {
            quote.BidPrice.Should().BeNull();
            quote.BidSize.Should().BeNull();
            quote.AskPrice.Should().Be(5.75m);
        }
        else
        {
            quote.AskPrice.Should().BeNull();
            quote.AskSize.Should().BeNull();
            quote.BidPrice.Should().Be(5.25m);
        }
        quote.MidPrice.Should().BeNull();
        quote.Spread.Should().BeNull();
        quote.NotionalValue.Should().BeNull();
    }

    [Fact]
    public async Task GetChainSnapshotAsync_ExplicitZeroBidAndSize_RemainsDifferentFromMissing()
    {
        var snapshot = Snapshot();
        snapshot["last_quote"]!["bid"] = 0;
        snapshot["last_quote"]!["bid_size"] = 0;
        using var handler = ChainHandler(Reference(), snapshot);
        using var http = new HttpClient(handler);

        var chain = await CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);

        var quote = chain!.Calls.Should().ContainSingle().Which;
        quote.BidPrice.Should().Be(0m);
        quote.BidSize.Should().Be(0L);
        quote.AskPrice.Should().Be(5.75m);
        quote.MidPrice.Should().BeNull();
    }

    [Fact]
    public async Task GetChainSnapshotAsync_AbsentSizesVolumeAndOpenInterest_RemainUnknown()
    {
        var snapshot = Snapshot();
        snapshot["last_quote"]!.AsObject().Remove("bid_size");
        snapshot["last_quote"]!.AsObject().Remove("ask_size");
        snapshot["day"]!.AsObject().Remove("volume");
        snapshot.Remove("open_interest");
        using var handler = ChainHandler(Reference(), snapshot);
        using var http = new HttpClient(handler);

        var chain = await CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);

        var quote = chain!.Calls.Should().ContainSingle().Which;
        quote.BidSize.Should().BeNull();
        quote.AskSize.Should().BeNull();
        quote.Volume.Should().BeNull();
        quote.OpenInterest.Should().BeNull();
        quote.MidPrice.Should().Be(5.5m, "both observed prices remain present while their sizes are unknown");
    }

    [Fact]
    public async Task GetChainSnapshotAsync_NoTradeYetInSession_PreservesZeroVolumeAndDoesNotTreatPreviousCloseAsLastTrade()
    {
        var snapshot = Snapshot();
        snapshot.Remove("last_trade");
        snapshot["day"]!.AsObject().Remove("close");
        snapshot["day"]!.AsObject().Remove("last_updated");
        snapshot["day"]!["volume"] = 0;
        using var handler = ChainHandler(Reference(), snapshot);
        using var http = new HttpClient(handler);

        var chain = await CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);

        var quote = chain!.Calls.Should().ContainSingle().Which;
        quote.Volume.Should().Be(0L);
        quote.LastPrice.Should().BeNull();
        quote.Observation!.DailyClose.Should().BeNull();
        quote.Observation.PreviousClose.Should().Be(5.1m);
        quote.Observation.DailyBar?.ObservedAt.Should().BeNull();
        quote.Observation.Trade.Should().BeNull();
    }

    [Fact]
    public async Task GetChainSnapshotAsync_DailyBarWithoutEntitledQuoteOrTrade_KeepsSessionCloseSeparate()
    {
        var snapshot = Snapshot();
        snapshot.Remove("last_quote");
        snapshot.Remove("last_trade");
        using var handler = ChainHandler(Reference(), snapshot);
        using var http = new HttpClient(handler);

        var chain = await CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);

        var quote = chain!.Calls.Should().ContainSingle().Which;
        quote.Timestamp.Should().Be(AtNanoseconds(DayNanos));
        quote.BidPrice.Should().BeNull();
        quote.AskPrice.Should().BeNull();
        quote.LastPrice.Should().BeNull();
        quote.Observation!.DailyClose.Should().Be(5.4m);
        quote.Observation.Quote.Should().BeNull();
    }

    [Theory]
    [InlineData("missing-price")]
    [InlineData("zero-price")]
    [InlineData("missing-underlying")]
    public async Task GetChainSnapshotAsync_UnderlyingUnavailable_DoesNotInventOneDollar(string mode)
    {
        var snapshot = Snapshot();
        if (mode == "missing-underlying")
            snapshot.Remove("underlying_asset");
        else if (mode == "missing-price")
            snapshot["underlying_asset"]!.AsObject().Remove("price");
        else
            snapshot["underlying_asset"]!["price"] = 0;
        using var handler = ChainHandler(Reference(), snapshot);
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.Unavailable);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_QuoteHasNoSourceTime_CannotUseAcquisitionTimeToClaimFreshness()
    {
        var snapshot = Snapshot();
        snapshot["last_quote"]!.AsObject().Remove("last_updated");
        using var handler = ChainHandler(Reference(), snapshot);
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.Unavailable);
    }

    [Theory]
    [InlineData("bid", -1L)]
    [InlineData("bid_size", -1L)]
    [InlineData("ask", -1L)]
    [InlineData("ask_size", -1L)]
    [InlineData("last_updated", -1L)]
    [InlineData("last_updated", long.MaxValue)]
    public async Task GetChainSnapshotAsync_InvalidFinancialObservation_IsRejected(string field, long value)
    {
        var snapshot = Snapshot();
        snapshot["last_quote"]![field] = value;
        using var handler = ChainHandler(Reference(), snapshot);
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.MalformedPayload);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_UnknownFeedLabels_AreNotUpgradedToRealTime()
    {
        var snapshot = Snapshot();
        snapshot["last_quote"]!.AsObject().Remove("timeframe");
        snapshot["underlying_asset"]!["timeframe"] = "FUTURE-UNKNOWN-FEED";
        using var handler = ChainHandler(Reference(), snapshot);
        using var http = new HttpClient(handler);

        var chain = await CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);

        var quote = chain!.Calls.Should().ContainSingle().Which;
        quote.Observation!.Quote!.Timeframe.Should().BeNull();
        quote.Observation.Underlying!.Timeframe.Should().Be("FUTURE-UNKNOWN-FEED");
    }

    private static DateTimeOffset AtNanoseconds(long nanoseconds)
        => DateTimeOffset.UnixEpoch.AddTicks(nanoseconds / 100);
}
