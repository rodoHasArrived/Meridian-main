using System.Web;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaOptionsChainProviderTests
{
    [Theory]
    [InlineData(true, "paper-api.alpaca.markets")]
    [InlineData(false, "api.alpaca.markets")]
    public async Task GetExpirationsAsync_TradingEnvironmentAndForwardHorizon_AreExplicit(bool sandbox, string host)
    {
        using var timeout = Deadline();
        using var handler = new Handler((request, _) =>
        {
            request.Headers.GetValues("APCA-API-KEY-ID").Should().Equal(KeyId);
            request.Headers.GetValues("APCA-API-SECRET-KEY").Should().Equal(SecretKey);
            request.RequestUri!.Query.Should().NotContain(KeyId).And.NotContain(SecretKey);
            return request.RequestUri.AbsolutePath == ContractPath
                ? Json(Contracts([Contract(expiry: new DateOnly(2027, 1, 15)), Contract(), Contract(right: "P")]))
                : DefaultResponse(request);
        });
        using var http = new HttpClient(handler);

        var expirations = await Create(http, sandbox).GetExpirationsAsync("ACME", timeout.Token);

        expirations.Should().Equal(Expiry, new DateOnly(2027, 1, 15));
        var request = handler.Requests.Single(uri => uri.AbsolutePath == ContractPath);
        request.Host.Should().Be(host);
        var query = HttpUtility.ParseQueryString(request.Query);
        query["underlying_symbols"].Should().Be("ACME");
        query["status"].Should().Be("active");
        query["show_deliverables"].Should().Be("true");
        query["limit"].Should().Be("10000");
        query["expiration_date"].Should().BeNull();
        query["expiration_date_lte"].Should().Be("2031-12-10",
            "the vendor's omitted upper bound would silently limit discovery to the upcoming weekend");
    }

    [Fact]
    public async Task GetStrikesAsync_ExactExpirationAndStringStrikes_ReturnsDistinctSortedStrikes()
    {
        using var timeout = Deadline();
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath == ContractPath
            ? Json(Contracts([Contract(272.5m), Contract(270m, "P"), Contract(270m)]))
            : DefaultResponse(request));
        using var http = new HttpClient(handler);

        var strikes = await Create(http).GetStrikesAsync("ACME", Expiry, timeout.Token);

        strikes.Should().Equal(270m, 272.5m);
        var query = HttpUtility.ParseQueryString(handler.Requests.Single(uri => uri.AbsolutePath == ContractPath).Query);
        query["expiration_date"].Should().Be("2026-12-18");
        query["show_deliverables"].Should().Be("true");
    }

    [Theory]
    [InlineData("expirations")]
    [InlineData("strikes")]
    public async Task ContractDiscovery_ValidExhaustedEmptyPopulation_IsSuccessfulEmpty(string operation)
    {
        using var timeout = Deadline();
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath == ContractPath
            ? Json(Contracts([])) : DefaultResponse(request));
        using var http = new HttpClient(handler);

        var result = await FetchAsync(Create(http), operation, timeout.Token);

        result.Should().BeAssignableTo<System.Collections.IEnumerable>().Which.Cast<object>().Should().BeEmpty();
        handler.Requests.Count(uri => uri.AbsolutePath == ContractPath).Should().Be(1);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_ExhaustedEmptyContractsAndSnapshots_IsSuccessfulEmpty()
    {
        using var timeout = Deadline();
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath switch
        {
            ContractPath => Json(Contracts([])),
            SnapshotPath => Json(Snapshots([])),
            _ => DefaultResponse(request)
        });
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        chain.Should().BeNull();
        handler.Requests.Should().Contain(uri => uri.AbsolutePath == ContractPath)
            .And.Contain(uri => uri.AbsolutePath == SnapshotPath);
    }

    [Theory]
    [InlineData("metadata")]
    [InlineData("snapshot")]
    public async Task GetChainSnapshotAsync_OnlyOnePopulationEmpty_IsIncomplete(string emptyPopulation)
    {
        using var timeout = Deadline();
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath switch
        {
            ContractPath when emptyPopulation == "metadata" => Json(Contracts([])),
            SnapshotPath when emptyPopulation == "snapshot" => Json(Snapshots([])),
            _ => DefaultResponse(request)
        });
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
    }

    [Fact]
    public async Task GetOptionQuoteAsync_UsesNativeContractMetadataAndExactSingleSnapshotRoute()
    {
        using var timeout = Deadline();
        using var handler = Market();
        using var http = new HttpClient(handler);

        var quote = await Create(http).GetOptionQuoteAsync(RequestedContract(), timeout.Token);

        quote!.Symbol.Should().Be(Ticker());
        quote.Contract.OccSymbol.Should().Be(Ticker());
        quote.BidPrice.Should().Be(4.90m);
        quote.AskPrice.Should().Be(5.10m);
        quote.UnderlyingPrice.Should().Be(101m);
        var metadataRequest = handler.Requests.Single(uri => uri.AbsolutePath == ContractPath + "/" + Ticker());
        metadataRequest.Query.Should().BeEmpty("the single-contract endpoint returns deliverables without the list-only query parameter");
        var snapshotRequest = handler.Requests.Single(uri => uri.AbsolutePath == SingleSnapshotPath);
        HttpUtility.ParseQueryString(snapshotRequest.Query)["symbols"].Should().Be(Ticker());
        handler.Requests.Should().NotContain(uri => uri.AbsolutePath == SnapshotPath);
    }

    [Theory]
    [InlineData("AAPL261111C00270000", OptionRight.Call, 270)]
    [InlineData("AAPL261111P00272500", OptionRight.Put, 272.5)]
    [InlineData("CVX261120P00150000", OptionRight.Put, 150)]
    [InlineData("C261120P00065000", OptionRight.Put, 65)]
    [InlineData("PCG261120C00017500", OptionRight.Call, 17.5)]
    public void TryParseOccRightAndStrike_RootContainingCOrP_DoesNotChangeContractRight(string ticker, OptionRight right, double strike)
    {
        AlpacaOptionsChainProvider.TryParseOccRightAndStrike(ticker, out var actualRight, out var actualStrike).Should().BeTrue();
        actualRight.Should().Be(right);
        actualStrike.Should().Be((decimal)strike);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ACME")]
    [InlineData("ACME261120X00100000")]
    [InlineData("ACME261120C0010000A")]
    [InlineData("ACME261120C00000000")]
    [InlineData("ACMEXXXXXXC00100000")]
    public void TryParseOccRightAndStrike_MalformedNativeIdentity_IsRejected(string ticker)
        => AlpacaOptionsChainProvider.TryParseOccRightAndStrike(ticker, out _, out _).Should().BeFalse();

    [Fact]
    public void SelectStrikesAroundTheMoney_UnevenSpacing_KeepsBothSides()
        => AlpacaOptionsChainProvider.SelectStrikesAroundTheMoney([90m, 100m, 101m, 102m], 100m, 1)
            .Should().Equal(90m, 100m, 101m);

    [Fact]
    public void SelectStrikesAroundTheMoney_ZeroRange_SelectsOnlyTheNearestStrike()
        => AlpacaOptionsChainProvider.SelectStrikesAroundTheMoney([90m, 100m, 105m], 101m, 0)
            .Should().Equal(100m);

    [Theory]
    [InlineData(80, 1, new[] { 90, 100 })]
    [InlineData(500, 1, new[] { 110, 120 })]
    [InlineData(104, 2, new[] { 90, 100, 110, 120 })]
    [InlineData(105, 1, new[] { 90, 100, 110 })]
    [InlineData(100, int.MaxValue, new[] { 90, 100, 110, 120 })]
    public void SelectStrikesAroundTheMoney_ListingBoundaries_AreClipped(int price, int range, int[] expected)
        => AlpacaOptionsChainProvider.SelectStrikesAroundTheMoney([90m, 100m, 110m, 120m], price, range)
            .Should().Equal(expected.Select(value => (decimal)value));
}
