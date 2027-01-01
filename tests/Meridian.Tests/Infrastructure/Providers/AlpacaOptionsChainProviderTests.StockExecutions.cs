using System.Text.Json.Nodes;
using System.Web;
using FluentAssertions;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaOptionsChainProviderTests
{
    [Theory]
    [InlineData("delayed_sip", false, "B", "M", 1500)]
    [InlineData("delayed_sip", true, "B", "9", 0)]
    [InlineData("sip", false, "A", "Q", 250)]
    [InlineData("sip", true, "B", "M", 1500)]
    [InlineData("iex", false, "C", "9", 100)]
    [InlineData("iex", true, "C", "Q", 250)]
    public async Task OfficialStockPricesCannotSelectStrikesOrPriceAnOption(
        string feed, bool single, string tape, string condition, long size)
    {
        using var timeout = Deadline();
        var underlying = Underlying();
        var trade = underlying["trade"]!;
        trade["s"] = size;
        trade["z"] = tape;
        trade["x"] = feed == "iex" ? "V" : "P";
        trade["i"] = 321;
        trade["c"] = new JsonArray(tape == "C" ? "@" : " ", condition);
        using var handler = Market(underlying: underlying);
        using var http = new HttpClient(handler);
        var provider = Create(http, underlyingFeed: feed);

        Func<Task> read = single
            ? () => provider.GetOptionQuoteAsync(RequestedContract(), timeout.Token)
            : () => provider.GetChainSnapshotAsync("ACME", Expiry, strikeRange: 0, ct: timeout.Token);

        var error = (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which;
        error.Outcome.Should().Be(OptionsDataOutcome.Unavailable);
        error.ReasonCode.Should().Be("underlying-price-report");
        var request = handler.Requests.Single(uri => uri.AbsolutePath == UnderlyingPath);
        HttpUtility.ParseQueryString(request.Query)["feed"].Should().Be(feed);
    }

    [Theory]
    [InlineData("s", null)]
    [InlineData("s", "null")]
    [InlineData("s", "0")]
    [InlineData("s", "-1")]
    [InlineData("s", "4294967296")]
    [InlineData("x", null)]
    [InlineData("i", null)]
    [InlineData("i", "-1")]
    [InlineData("i", "1.5")]
    [InlineData("i", "18446744073709551616")]
    [InlineData("z", null)]
    [InlineData("z", "\"D\"")]
    [InlineData("u", "\"canceled\"")]
    [InlineData("u", "\"incorrect\"")]
    [InlineData("u", "\"unrecognized\"")]
    [InlineData("u", "null")]
    [InlineData("c", null)]
    [InlineData("c", "null")]
    [InlineData("c", "\"M\"")]
    [InlineData("c", "[9]")]
    [InlineData("c", "[null]")]
    [InlineData("c", "[\"M \"]")]
    [InlineData("c", "[\"\\n\"]")]
    [InlineData("c", "[\"M\"]")]
    public async Task IncompleteOrInvalidStockTradeCannotSupplyTheUnderlying(
        string field, string? json)
    {
        using var timeout = Deadline();
        var underlying = Underlying();
        var trade = underlying["trade"]!.AsObject();
        if (json is null)
            trade.Remove(field);
        else
            trade[field] = JsonNode.Parse(json);
        using var handler = Market(underlying: underlying);
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var failure = (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which;
        failure.Outcome.Should().Be(OptionsDataOutcome.Unavailable);
        handler.Requests.Count(uri => uri.AbsolutePath == UnderlyingPath).Should().Be(1);
    }

    [Theory]
    [InlineData("iex", "V")]
    [InlineData("sip", null)]
    [InlineData("delayed_sip", "P")]
    public async Task PriceSizeAndTimeAloneCannotProveAnExecution(string feed, string? venue)
    {
        using var timeout = Deadline();
        var underlying = Underlying();
        var stock = underlying["trade"]!.AsObject();
        stock.Remove("i");
        stock.Remove("z");
        stock.Remove("c");
        stock.Remove("x");
        if (venue is not null)
            stock["x"] = venue;
        using var handler = Market(underlying: underlying);
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http, underlyingFeed: feed)
            .GetOptionQuoteAsync(RequestedContract(), timeout.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>())
            .Which.ReasonCode.Should().Be("invalid-underlying-conditions");
    }

    [Fact]
    public async Task FullUnsignedNativeIdAndSizeAreValidForAnExecution()
    {
        using var timeout = Deadline();
        var underlying = Underlying();
        var stock = underlying["trade"]!;
        stock["i"] = ulong.MaxValue;
        stock["s"] = uint.MaxValue;
        stock["c"] = new JsonArray();
        using var handler = Market(underlying: underlying);
        using var http = new HttpClient(handler);

        var quote = await Create(http).GetOptionQuoteAsync(RequestedContract(), timeout.Token);

        quote!.UnderlyingPrice.Should().Be(101m);
        quote.Observation!.Underlying.TradeSizeContracts.Should().BeNull();
    }

    [Theory]
    [InlineData("O", null, "M")]
    [InlineData("6", null, "Q")]
    [InlineData("T", "corrected", "9")]
    public async Task AuctionAndCorrectedSalesRemainEligibleAndOptionCodesRemainIndependent(
        string stockCondition, string? update, string optionCondition)
    {
        using var timeout = Deadline();
        var underlying = Underlying();
        var stock = underlying["trade"]!;
        stock["c"] = new JsonArray(" ", stockCondition);
        stock["z"] = "B";
        stock["x"] = "P";
        if (update is not null)
            stock["u"] = update;
        var snapshot = Snapshot();
        snapshot["latestTrade"]!["c"] = optionCondition;
        using var handler = Market(snapshot: snapshot, underlying: underlying);
        using var http = new HttpClient(handler);

        var chain = await Create(http, underlyingFeed: "delayed_sip")
            .GetChainSnapshotAsync("ACME", Expiry, strikeRange: 0, ct: timeout.Token);

        chain!.UnderlyingPrice.Should().Be(101m);
        chain.Observation!.Underlying!.SourceTimestampText.Should().Be(UnderlyingTime);
        var quote = chain.Calls.Should().ContainSingle().Subject;
        quote.LastPrice.Should().Be(4.95m);
        quote.Observation!.Trade!.ConditionCode.Should().Be(optionCondition);
    }
}
