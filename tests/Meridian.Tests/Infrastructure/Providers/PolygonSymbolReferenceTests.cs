using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Meridian.Contracts.Domain;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

[Trait("Category", "Unit")]
public sealed class PolygonSymbolReferenceTests
{
    private const string Overview = """
        {"status":"OK","results":{"ticker":"TEST.A","name":"Example Inc.","cik":"0000000123",
        "composite_figi":"COMPOSITE","share_class_figi":"CLASS","currency_name":"usd",
        "weighted_shares_outstanding":1200,"market_cap":30000.25}}
        """;

    [Theory]
    [InlineData("TEST.B")]
    [InlineData("TEST")]
    [InlineData("test.a")]
    [InlineData("")]
    public async Task AResponseForAnotherTickerCannotPopulateTheRequestedSymbol(string returned)
    {
        using var client = Respond(Overview.Replace("TEST.A", returned));
        using var provider = new PolygonSymbolSearchProvider("fixture", client);
        (await provider.GetDetailsAsync(new SymbolId("test.a"))).Should().BeNull();
    }

    [Theory]
    [InlineData("""{"results":{"ticker":"TEST.A"}}""")]
    [InlineData("""{"status":"OK","results":{"name":"Example"}}""")]
    [InlineData("""{"status":"ERROR","results":{"ticker":"TEST.A"}}""")]
    [InlineData("""{"status":"OK","error":"restricted","results":{"ticker":"TEST.A"}}""")]
    [InlineData("""{"status":"OK","errors":[],"results":{"ticker":"TEST.A"}}""")]
    [InlineData("""{"status":"OK","results":{"ticker":"WRONG","ticker":"TEST.A"}}""")]
    [InlineData("""{"status":"OK","results":{"ticker":"TEST.A","market_cap":1,"market_cap":2}}""")]
    public async Task AnAmbiguousOrFailedLookupCannotBeUsedForDetails(string body)
    {
        using var client = Respond(body);
        using var provider = new PolygonSymbolSearchProvider("fixture", client);
        (await provider.GetDetailsAsync(new SymbolId("TEST.A"))).Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted, false)]
    [InlineData(HttpStatusCode.PartialContent, false)]
    [InlineData(HttpStatusCode.OK, true)]
    public async Task PartialResultsCannotConfirmReferenceData(HttpStatusCode status, bool range)
    {
        using var client = Respond(Overview, status, range);
        using var provider = new PolygonSymbolSearchProvider("fixture", client);
        (await provider.GetDetailsAsync(new SymbolId("TEST.A"))).Should().BeNull();
    }

    [Fact]
    public async Task AnIssuerIdentifierIsNotACusipAndACompositeIsNotAnIndividualFigi()
    {
        using var client = Respond(Overview);
        using var provider = new PolygonSymbolSearchProvider("fixture", client);
        var row = await provider.GetDetailsAsync(new SymbolId("test.a"));
        row.Should().NotBeNull();
        row!.Symbol.Should().Be("TEST.A");
        row.Cusip.Should().BeNull();
        row.Cik.Should().Be("0000000123");
        row.Figi.Should().BeNull();
        row.CompositeFigi.Should().Be("COMPOSITE");
        row.ShareClassFigi.Should().Be("CLASS");
    }

    [Fact]
    public async Task ShareWeightsAndReceiptTimeDoNotEstablishClassSharesOrTheSourceUpdateTime()
    {
        using var client = Respond(Overview);
        using var provider = new PolygonSymbolSearchProvider("fixture", client);
        var row = await provider.GetDetailsAsync(new SymbolId("TEST.A"));
        row.Should().NotBeNull();
        row!.SharesOutstanding.Should().BeNull();
        row.WeightedSharesOutstanding.Should().Be(1200);
        row.LastUpdated.Should().BeNull();
        row.RetrievedAt.Should().NotBeNull();
        row.MarketCap.Should().Be(30000.25m);
    }

    [Fact]
    public async Task AReportedShareClassCountIsIndependentOfTheWeightedCount()
    {
        var json = Overview.Replace("\"weighted_shares_outstanding\"", "\"share_class_shares_outstanding\":950,\"weighted_shares_outstanding\"");
        using var client = Respond(json);
        using var provider = new PolygonSymbolSearchProvider("fixture", client);
        var row = await provider.GetDetailsAsync(new SymbolId("TEST.A"));
        row!.SharesOutstanding.Should().Be(950);
        row.WeightedSharesOutstanding.Should().Be(1200);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestAuthenticationStaysWithTheIndividualRequest(bool search)
    {
        Uri? url = null;
        AuthenticationHeaderValue? authorization = null;
        using var client = new HttpClient(new StubHttpMessageHandler(request =>
        {
            url = request.RequestUri;
            authorization = request.Headers.Authorization;
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(search ? """{"status":"OK","results":[{"ticker":"TEST.A"}]}""" : Overview)
            };
        }));
        using var provider = new PolygonSymbolSearchProvider("fixture", client);
        if (search)
            (await provider.SearchAsync("TEST.A", 1, CancellationToken.None)).Should().ContainSingle();
        else
            (await provider.GetDetailsAsync(new SymbolId("test.a"))).Should().NotBeNull();
        url!.Host.Should().Be("api.polygon.io");
        url.Query.Should().NotContainEquivalentOf("apiKey").And.NotContain("fixture");
        authorization!.Scheme.Should().Be("Bearer");
        authorization.Parameter.Should().Be("fixture");
        client.DefaultRequestHeaders.Authorization.Should().BeNull();
    }

    [Theory]
    [InlineData("""{"status":"ERROR","results":[{"ticker":"AAPL"}]}""")]
    [InlineData("""{"status":"OK","error":"restricted","results":[{"ticker":"AAPL"}]}""")]
    [InlineData("""{"status":"OK","results":[{"ticker":"MSFT","ticker":"AAPL"}]}""")]
    public async Task AnInvalidSearchPageCannotEstablishAvailability(string body)
    {
        using var client = Respond(body);
        using var provider = new PolygonSymbolSearchProvider("fixture", client);
        (await provider.IsAvailableAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"status":"OK","count":1,"results":[]}""", false, 0)]
    [InlineData("""{"status":"OK","count":0,"results":[{"ticker":"AAPL"}]}""", false, 0)]
    [InlineData("""{"status":"OK","count":null,"results":[]}""", false, 0)]
    [InlineData("""{"status":"OK","count":0,"results":[]}""", true, 0)]
    [InlineData("""{"status":"OK","count":0,"results":[],"next_url":"next"}""", false, 0)]
    [InlineData("""{"status":"OK","results":[]}""", true, 0)]
    [InlineData("""{"status":"OK","count":1,"results":[{"ticker":"AAPL"}],"next_url":"next"}""", true, 1)]
    public async Task AutocompleteCannotCacheAnInconsistentPage(string json, bool complete, int count)
    {
        using var client = Respond(json);
        using var provider = new PolygonSymbolSearchProvider("fixture", client);
        var page = await provider.SearchForAutocompleteAsync("AAPL", 10, null, null, default);
        page.Completed.Should().Be(complete);
        page.Results.Should().HaveCount(count);
    }

    private static HttpClient Respond(string body, HttpStatusCode status = HttpStatusCode.OK, bool range = false)
        => new(new StubHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body) };
            if (range)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 9, 100);
            return response;
        }));
}
