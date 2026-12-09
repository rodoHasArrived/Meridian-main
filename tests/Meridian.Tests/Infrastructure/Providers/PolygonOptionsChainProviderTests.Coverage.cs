using System.Globalization;
using System.Text.Json.Nodes;
using System.Web;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Exceptions;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class PolygonOptionsChainProviderTests
{
    [Fact]
    public async Task GetChainSnapshotAsync_QuotesArriveOnDifferentPages_RetainsEachAcquisitionRequestId()
    {
        using var handler = new RecordingHandler((request, _) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == ReferencePath)
                return Page([Reference(100m), Reference(105m)]);
            return HttpUtility.ParseQueryString(uri.Query)["cursor"] is null
                ? IdentifiedPage([Snapshot(100m)], "snapshot-page-one", Continuation(SnapshotPath, "second"))
                : IdentifiedPage([Snapshot(105m)], "snapshot-page-two");
        });
        using var http = new HttpClient(handler);

        var chain = await CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);

        chain.Should().NotBeNull();
        chain!.Calls.Single(quote => quote.Contract.Strike == 100m).Observation!.RequestId
            .Should().Be("snapshot-page-one");
        chain.Calls.Single(quote => quote.Contract.Strike == 105m).Observation!.RequestId
            .Should().Be("snapshot-page-two");
        handler.Requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_NarrowStrikeRange_AdmitsCompletePaginationBeforeSelectingATM()
    {
        using var handler = new RecordingHandler((request, _) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == ReferencePath)
                return Page([Reference(100m), Reference(105m), Reference(110m)]);
            return HttpUtility.ParseQueryString(uri.Query)["cursor"] is null
                ? Page([Snapshot(100m)], Continuation(SnapshotPath, "second"))
                : Page([Snapshot(105m), Snapshot(110m)]);
        });
        using var http = new HttpClient(handler);

        var chain = await CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, strikeRange: 0, ct: TestToken);

        chain.Should().NotBeNull();
        chain!.Strikes.Should().Equal(105m);
        chain.Calls.Should().ContainSingle().Which.Contract.Strike.Should().Be(105m);
        handler.Requests.Count(uri => uri.AbsolutePath == SnapshotPath).Should().Be(2,
            "ATM lies on a later page and narrowing is not permission to truncate source coverage");
    }

    [Fact]
    public async Task GetChainSnapshotAsync_MalformedContractOutsideNarrowStrikeRange_StillRejectsTheChain()
    {
        var malformed = Snapshot(110m);
        malformed["details"]!["strike_price"] = 111m;
        using var handler = new RecordingHandler((request, _) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == ReferencePath)
                return Page([Reference(105m), Reference(110m)]);
            return HttpUtility.ParseQueryString(uri.Query)["cursor"] is null
                ? Page([Snapshot(105m)], Continuation(SnapshotPath, "second"))
                : Page([malformed]);
        });
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, strikeRange: 0, ct: TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.MalformedPayload);
        handler.Requests.Count(uri => uri.AbsolutePath == SnapshotPath).Should().Be(2);
    }

    [Theory]
    [InlineData("100.125")]
    [InlineData("99999.999")]
    public async Task GetOptionQuoteAsync_ExactlyRepresentableFractionalStrike_UsesAllThreeOCCDecimals(string value)
    {
        var strike = decimal.Parse(value, CultureInfo.InvariantCulture);
        using var handler = SingleHandler(Reference(strike), Snapshot(strike));
        using var http = new HttpClient(handler);
        var contract = new OptionContractSpec("ACME", strike, Expiration, OptionRight.Call);

        var quote = await CreateSut(http).GetOptionQuoteAsync(contract, TestToken);

        quote.Should().NotBeNull();
        quote!.Contract.Strike.Should().Be(strike);
        quote.Symbol.Should().Be(NativeTicker(strike));
        handler.Requests.Should().AllSatisfy(uri =>
            Uri.UnescapeDataString(uri.AbsolutePath).Should().EndWith("/" + NativeTicker(strike)));
    }

    [Theory]
    [InlineData("100.0001")]
    [InlineData("100000")]
    [InlineData("79228162514264337593543950335")]
    public async Task GetOptionQuoteAsync_UnrepresentableStrike_FailsExplicitlyWithoutRoundingOrOverflow(string value)
    {
        var strike = decimal.Parse(value, CultureInfo.InvariantCulture);
        using var handler = SingleHandler(Reference(), Snapshot());
        using var http = new HttpClient(handler);
        var contract = new OptionContractSpec("ACME", strike, Expiration, OptionRight.Call);

        Func<Task> fetch = () => CreateSut(http).GetOptionQuoteAsync(contract, TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.Unavailable);
        handler.Requests.Should().BeEmpty("no exact OCC identity exists for the requested strike");
    }

    private static HttpResponseMessage IdentifiedPage(IEnumerable<JsonObject> rows, string requestId, string? next = null)
        => Json(new JsonObject
        {
            ["status"] = "OK",
            ["request_id"] = requestId,
            ["results"] = new JsonArray(rows.Select(row => row.DeepClone()).ToArray()),
            ["next_url"] = next,
        }.ToJsonString());
}
