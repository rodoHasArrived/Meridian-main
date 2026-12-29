using System.Text.Json;
using FluentAssertions;
using Meridian.Core.Serialization;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaOptionsChainProviderTests
{
    private sealed class ObservationCredentials(string? tenant) : ICredentialContext
    {
        public string? ProvenanceTenantId => tenant;
        public string? ProvenanceConnectionId => "connection-0123456789abcdef01234567";
        public string? Get(string name) => null;
        public bool IsConfigured(string name) => false;
    }

    [Theory]
    [InlineData("tenant-a", null)]
    [InlineData(null, "connection-0123456789abcdef01234567")]
    public async Task GetChainSnapshotAsync_SharedObservationsExcludeTenantConnections(string? tenant, string? expected)
    {
        using var timeout = Deadline();
        using var handler = Market();
        using var http = new HttpClient(handler);
        var provider = ProviderRuntimeProvenance.Attach(Create(http), new ObservationCredentials(tenant));

        var chain = await provider.GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        chain!.Observation!.Provenance.ConnectionId.Should().Be(expected);
        chain.Calls.Single().Observation!.Provenance.ConnectionId.Should().Be(expected);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_SameDayExpiryWithoutGreeksOrIv_RetainsObservedQuote()
    {
        using var timeout = Deadline();
        var expiry = DateOnly.FromDateTime(ReceiptTime.UtcDateTime);
        var snapshot = Snapshot();
        snapshot.Remove("greeks");
        snapshot.Remove("impliedVolatility");
        using var handler = Market(Contract(expiry: expiry), snapshot);
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", expiry, ct: timeout.Token);

        var quote = chain!.Calls.Should().ContainSingle().Which;
        quote.Contract.Expiration.Should().Be(expiry);
        quote.BidPrice.Should().Be(4.90m);
        quote.AskPrice.Should().Be(5.10m);
        quote.Delta.Should().BeNull();
        quote.Gamma.Should().BeNull();
        quote.Theta.Should().BeNull();
        quote.Vega.Should().BeNull();
        quote.ImpliedVolatility.Should().BeNull();
        quote.Timestamp.Should().Be(SourceTime(QuoteNanoseconds));
    }

    [Fact]
    public async Task GetChainSnapshotAsync_IndependentObservationTimes_PreserveSourcePrecisionAndMetadataDate()
    {
        using var timeout = Deadline();
        using var handler = Market();
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var quote = chain!.Calls.Should().ContainSingle().Which;
        quote.Timestamp.Should().Be(SourceTime(QuoteNanoseconds)).And.NotBe(ReceiptTime);
        quote.BidPrice.Should().Be(4.90m);
        quote.AskPrice.Should().Be(5.10m);
        quote.LastPrice.Should().Be(4.95m);
        quote.OpenInterest.Should().Be(237);
        quote.Delta.Should().Be(0.55m);
        quote.Rho.Should().Be(0.01m);
        quote.ImpliedVolatility.Should().Be(0.25m);
        quote.Volume.Should().BeNull("last trade size is not daily option volume");
        var evidence = quote.Observation!;
        evidence.ReceiptTimestamp.Should().Be(ReceiptTime);
        evidence.ContractReceiptTimestamp.Should().Be(ReceiptTime);
        evidence.ContractNativeId.Should().Be("20261218-0000-0000-0001-000000100000");
        evidence.UnderlyingNativeId.Should().Be(UnderlyingId);
        var deliverable = evidence.Deliverables.Should().ContainSingle().Which;
        deliverable.Symbol.Should().Be("ACME");
        deliverable.AssetId.Should().Be(UnderlyingId);
        deliverable.Amount.Should().Be(100m);
        deliverable.AllocationPercentage.Should().Be(100m);
        deliverable.SettlementType.Should().Be("T+1");
        deliverable.SettlementMethod.Should().Be("CCC");
        deliverable.DelayedSettlement.Should().BeFalse();
        evidence.OpenInterestSourceDate.Should().Be(new DateOnly(2026, 12, 9));
        evidence.Quote.SourceTimestamp.Should().Be(SourceTime(QuoteNanoseconds));
        evidence.Quote.TimestampNanoseconds.Should().Be(QuoteNanoseconds);
        evidence.Quote.SourceTimestampText.Should().Be(QuoteTime);
        evidence.Trade!.SourceTimestamp.Should().Be(SourceTime(TradeNanoseconds));
        evidence.Trade.TimestampNanoseconds.Should().Be(TradeNanoseconds);
        evidence.Trade.SourceTimestampText.Should().Be(TradeTime);
        evidence.Underlying.SourceTimestamp.Should().Be(SourceTime(UnderlyingNanoseconds));
        evidence.Underlying.TimestampNanoseconds.Should().Be(UnderlyingNanoseconds);
        evidence.Underlying.SourceTimestampText.Should().Be(UnderlyingTime);
        chain.Observation!.ReferencePages.Should().Be(1);
        chain.Observation.SnapshotPages.Should().Be(1);
        chain.Observation.Underlying!.SourceTimestamp.Should().Be(SourceTime(UnderlyingNanoseconds));
        handler.Contents.Should().OnlyContain(content => content.IsDisposed);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_AbsentOptionalObservations_RemainUnknownInsteadOfZero()
    {
        using var timeout = Deadline();
        var contract = Contract();
        contract.Remove("open_interest");
        contract.Remove("open_interest_date");
        var snapshot = Snapshot();
        snapshot.Remove("latestTrade");
        snapshot.Remove("greeks");
        snapshot.Remove("impliedVolatility");
        using var handler = Market(contract, snapshot);
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var quote = chain!.Calls.Single();
        quote.LastPrice.Should().BeNull();
        quote.OpenInterest.Should().BeNull();
        quote.Volume.Should().BeNull();
        quote.Delta.Should().BeNull();
        quote.Gamma.Should().BeNull();
        quote.Theta.Should().BeNull();
        quote.Vega.Should().BeNull();
        quote.Rho.Should().BeNull();
        quote.ImpliedVolatility.Should().BeNull();
        quote.Observation!.OpenInterestSourceDate.Should().BeNull();
        quote.Observation.Trade.Should().BeNull();
    }

    [Fact]
    public async Task GetChainSnapshotAsync_OneSpaceIsANativeConditionAndMissingVenuesRemainUnknown()
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        snapshot["latestQuote"]!["c"] = " ";
        snapshot["latestQuote"]!.AsObject().Remove("bx");
        snapshot["latestTrade"]!.AsObject().Remove("c");
        using var handler = Market(snapshot: snapshot);
        using var http = new HttpClient(handler);
        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var observed = chain!.Calls.Single().Observation!;
        observed.Quote.ConditionCode.Should().Be(" ");
        observed.Quote.BidExchangeCode.Should().BeNull();
        observed.Quote.AskExchangeCode.Should().Be("B");
        observed.Trade!.ConditionCode.Should().BeNull();
        observed.Trade.ExchangeCode.Should().Be("A");
        observed.Trade.TradeSizeContracts.Should().Be(2);
    }

    [Theory]
    [InlineData("latestQuote", "c", "  ")]
    [InlineData("latestQuote", "bx", " ")]
    [InlineData("latestTrade", "x", "X|Y")]
    [InlineData("latestTrade", "c", "\t")]
    public async Task GetChainSnapshotAsync_MalformedOptionCodeCannotEstablishVenueOrCondition(string part, string key, string value)
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        snapshot[part]![key] = value;
        using var handler = Market(snapshot: snapshot);
        using var http = new HttpClient(handler);
        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);
        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Fact]
    public async Task GetChainSnapshotAsync_ActualZeroBidSizeAndOpenInterest_ArePreserved()
    {
        using var timeout = Deadline();
        var contract = Contract();
        contract["open_interest"] = "0";
        var snapshot = Snapshot();
        snapshot["latestQuote"]!["bp"] = 0m;
        snapshot["latestQuote"]!["bs"] = 0;
        using var handler = Market(contract, snapshot);
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var quote = chain!.Calls.Single();
        quote.BidPrice.Should().Be(0m);
        quote.BidSize.Should().Be(0);
        quote.OpenInterest.Should().Be(0);
        quote.MidPrice.Should().BeNull();
    }

    [Theory]
    [InlineData("bp")]
    [InlineData("ap")]
    [InlineData("bs")]
    [InlineData("as")]
    [InlineData("t")]
    public async Task GetChainSnapshotAsync_MissingRequiredQuoteField_CannotBecomeAnObservedZero(string field)
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        snapshot["latestQuote"]!.AsObject().Remove(field);
        using var handler = Market(snapshot: snapshot);
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Theory]
    [InlineData("quote-absent")]
    [InlineData("quote-null")]
    [InlineData("bid-null")]
    [InlineData("negative-bid")]
    [InlineData("negative-size")]
    public async Task GetChainSnapshotAsync_UnusableQuote_IsNotFilledFromTheLatestTrade(string failure)
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        switch (failure)
        {
            case "quote-absent":
                snapshot.Remove("latestQuote");
                break;
            case "quote-null":
                snapshot["latestQuote"] = null;
                break;
            case "bid-null":
                snapshot["latestQuote"]!["bp"] = null;
                break;
            case "negative-bid":
                snapshot["latestQuote"]!["bp"] = -1m;
                break;
            case "negative-size":
                snapshot["latestQuote"]!["bs"] = -1;
                break;
        }
        using var handler = Market(snapshot: snapshot);
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Theory]
    [InlineData("latestQuote", "not-a-time")]
    [InlineData("latestTrade", "not-a-time")]
    [InlineData("latestQuote", "2026-12-11T15:30:00Z")]
    [InlineData("latestTrade", "2026-12-11T15:30:00Z")]
    public async Task GetChainSnapshotAsync_MalformedOrFutureSourceTime_CannotUseRetrievalTime(string component, string time)
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        snapshot[component]!["t"] = time;
        using var handler = Market(snapshot: snapshot);
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Fact]
    public async Task GetChainSnapshotAsync_StaleQuoteAndUnderlying_RetainAgeInsteadOfAppearingFresh()
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        snapshot["latestQuote"]!["t"] = "2026-12-08T15:30:00Z";
        var underlying = Underlying();
        underlying["trade"]!["t"] = "2026-12-07T15:30:00Z";
        using var handler = Market(snapshot: snapshot, underlying: underlying);
        using var http = new HttpClient(handler);

        var chain = await Create(http, feed: "opra").GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var observation = chain!.Calls.Single().Observation!;
        observation.ReceiptTimestamp.Should().Be(ReceiptTime);
        observation.Quote.SourceTimestamp.Should().Be(new DateTimeOffset(2026, 12, 8, 15, 30, 0, TimeSpan.Zero));
        observation.Underlying.SourceTimestamp.Should().Be(new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.Zero));
        (observation.ReceiptTimestamp - observation.Quote.SourceTimestamp!.Value).Should().BeGreaterThan(TimeSpan.FromDays(2));
        observation.Quote.Feed.Should().Be("opra");
        observation.Quote.IsIndicative.Should().BeFalse("staleness does not change feed identity");
    }

    [Theory]
    [InlineData("wrong-symbol")]
    [InlineData("missing-price")]
    [InlineData("zero-price")]
    [InlineData("missing-time")]
    [InlineData("future-time")]
    public async Task GetChainSnapshotAsync_InvalidUnderlyingObservation_IsNotFabricated(string failure)
    {
        using var timeout = Deadline();
        var underlying = Underlying();
        switch (failure)
        {
            case "wrong-symbol":
                underlying["symbol"] = "OTHER";
                break;
            case "missing-price":
                underlying["trade"]!.AsObject().Remove("p");
                break;
            case "zero-price":
                underlying["trade"]!["p"] = 0;
                break;
            case "missing-time":
                underlying["trade"]!.AsObject().Remove("t");
                break;
            case "future-time":
                underlying["trade"]!["t"] = "2026-12-11T15:30:00Z";
                break;
        }
        using var handler = Market(underlying: underlying);
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Fact]
    public async Task GetChainSnapshotAsync_UndocumentedDailyBarAndLatestTradeSize_AreNotSessionVolume()
    {
        using var timeout = Deadline();
        var snapshot = Snapshot();
        snapshot["dailyBar"] = new System.Text.Json.Nodes.JsonObject { ["v"] = 2223, ["t"] = TradeTime };
        using var handler = Market(snapshot: snapshot);
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        chain!.Calls.Single().Volume.Should().BeNull();
    }

    [Theory]
    [InlineData("call")]
    [InlineData("put")]
    public async Task GetChainSnapshotAsync_OneOpenInterestObservationMissing_AggregateRatioIsUnknown(string missingSide)
    {
        using var timeout = Deadline();
        var secondCall = Contract(105m);
        var put = Contract(right: "P");
        var missing = missingSide == "call" ? secondCall : put;
        missing.Remove("open_interest");
        missing.Remove("open_interest_date");
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath switch
        {
            ContractPath => Json(Contracts([Contract(), secondCall, put])),
            SnapshotPath => Json(Snapshots([(Ticker(), Snapshot()), (Ticker(105m), Snapshot()), (Ticker(right: "P"), Snapshot())])),
            _ => DefaultResponse(request)
        });
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        chain!.Calls.First().OpenInterest.Should().Be(237);
        chain.PutCallOpenInterestRatio.Should().BeNull("a missing leg cannot be counted as an observed zero");
        chain.PutCallVolumeRatio.Should().BeNull("Alpaca snapshots provide no session-volume observations");
    }

    [Fact]
    public async Task GetChainSnapshotAsync_AllOpenInterestObservedAndPutInterestZero_RatioIsObservedZero()
    {
        using var timeout = Deadline();
        var put = Contract(right: "P");
        put["open_interest"] = "0";
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath switch
        {
            ContractPath => Json(Contracts([Contract(), put])),
            SnapshotPath => Json(Snapshots([(Ticker(), Snapshot()), (Ticker(right: "P"), Snapshot())])),
            _ => DefaultResponse(request)
        });
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        chain!.PutCallOpenInterestRatio.Should().Be(0m);
        chain.Puts.Single().OpenInterest.Should().Be(0);
        chain.PutCallVolumeRatio.Should().BeNull();
    }

    [Fact]
    public async Task MarketDataJsonContext_AlpacaObservationRoundTrip_PreservesTimesFeedsAndDatePrecision()
    {
        using var timeout = Deadline();
        using var handler = Market();
        using var http = new HttpClient(handler);
        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var json = JsonSerializer.Serialize(chain, MarketDataJsonContext.Default.OptionChainSnapshot);
        var restored = JsonSerializer.Deserialize(json, MarketDataJsonContext.Default.OptionChainSnapshot)!;

        restored.Calls.Single().Rho.Should().Be(0.01m);
        var evidence = restored.Calls.Single().Observation!;
        evidence.Quote.BidExchangeCode.Should().Be("C");
        evidence.Quote.AskExchangeCode.Should().Be("B");
        evidence.Quote.ConditionCode.Should().Be("A");
        evidence.Trade!.ExchangeCode.Should().Be("A");
        evidence.Trade.ConditionCode.Should().Be("I");
        evidence.Trade.TradeSizeContracts.Should().Be(2);
        evidence.Underlying.ExchangeCode.Should().Be("V");
        evidence.Underlying.TradeSizeContracts.Should().BeNull();
        restored.Calls.Single().Volume.Should().BeNull();
        evidence.Quote.SourceTimestampText.Should().Be(QuoteTime);
        evidence.Quote.TimestampNanoseconds.Should().Be(QuoteNanoseconds);
        evidence.Trade!.TimestampNanoseconds.Should().Be(TradeNanoseconds);
        evidence.Underlying.TimestampNanoseconds.Should().Be(UnderlyingNanoseconds);
        evidence.OpenInterestSourceDate.Should().Be(new DateOnly(2026, 12, 9));
        evidence.ContractReceiptTimestamp.Should().Be(ReceiptTime);
        evidence.Deliverables.Should().ContainSingle().Which.Amount.Should().Be(100m);
        evidence.ContractNativeId.Should().Be("20261218-0000-0000-0001-000000100000");
        evidence.Quote.Feed.Should().Be("indicative");
        evidence.Underlying.Feed.Should().Be("iex");
        evidence.IsIndicative.Should().BeTrue();
        restored.Calls.Single().Volume.Should().BeNull();
    }
}
