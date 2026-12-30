using System.Net;
using System.Text;
using FluentAssertions;
using Meridian.Application.Services;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

[Trait("Category", "Unit")]
public sealed class StockReferenceValidationTests
{
    private const string Reference = """{"status":"OK","results":{"ticker":"AAPL"}}""";

    [Theory]
    [InlineData(Reference, true)]
    [InlineData("{}", false)]
    [InlineData("bad json", false)]
    [InlineData("""{"status":"NOT_AUTHORIZED","message":"fixture-private"}""", false)]
    [InlineData("""{"status":"NOT_AUTHORIZED","results":{"ticker":"AAPL"}}""", false)]
    [InlineData("""{"status":"OK","results":{"ticker":"OTHER"}}""", false)]
    [InlineData("""{"status":"OK","results":{"ticker":"AAPL"},"error":"fixture-private"}""", false)]
    [InlineData("""{"status":"ERROR","status":"OK","results":{"ticker":"AAPL"}}""", false)]
    [InlineData("""{"status":"OK","results":{"ticker":"OTHER","ticker":"AAPL"}}""", false)]
    [InlineData("""{"status":"OK","results":[{"ticker":"AAPL"}]}""", false)]
    [InlineData("""{"status":"OK","results":{"ticker":"AAPL"},"errors":["fixture-private"]}""", false)]
    [InlineData("partial", false)]
    [InlineData("range", false)]
    [InlineData("forbidden", false)]
    [InlineData("interrupted", false)]
    public async Task PolygonProbesRequireTheRequestedTickerAndKeepPrivateTextOutOfResults(string fixture, bool valid)
    {
        var targets = new List<string>();
        using var handler = new StubHttpMessageHandler(request =>
        {
            targets.Add($"{request.Method} {request.RequestUri!.GetLeftPart(UriPartial.Path)}");
            if (fixture == "interrupted")
                throw new InvalidOperationException("fixture-private");

            var response = fixture switch
            {
                "partial" => Json(Reference, HttpStatusCode.PartialContent),
                "range" => Json(Reference),
                "forbidden" => Json("""{"error":"fixture-private","message":"fixture-private"}""", HttpStatusCode.Forbidden),
                _ => Json(fixture)
            };
            if (fixture == "range")
                response.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-100/200");
            return response;
        });
        using var http = new HttpClient(handler);
        await using var service = new CredentialValidationService(http);
        using var history = new PolygonHistoricalDataProvider("fixture-key", http);
        var primary = await service.ValidatePolygonAsync(new PolygonOptions("fixture-key"));
        var backfill = await service.ValidatePolygonBackfillAsync(new PolygonConfig(ApiKey: "fixture-key"));
        var available = await history.IsAvailableAsync();
        targets.Should().HaveCount(3)
            .And.OnlyContain(url => url == "GET https://api.polygon.io/v3/reference/tickers/AAPL");
        primary.IsValid.Should().Be(valid);
        backfill.IsValid.Should().Be(valid);
        available.Should().Be(valid);
        primary.Message.Should().NotContain("fixture-");
        backfill.Message.Should().NotContain("fixture-");
    }

    [Theory]
    [InlineData("""{"symbol":"AAPL","bars":[],"next_page_token":null}""", true)]
    [InlineData("""{"symbol":"AAPL","bars":[],"next_page_token":null,"code":40310000,"message":"fixture-private"}""", false)]
    [InlineData("""{"symbol":"AAPL","bars":[{"o":25,"c":25,"h":26,"l":24,"v":20,"t":"2024-01-02T05:00:00Z"}],"next_page_token":null}""", true)]
    [InlineData("""{"symbol":"AAPL","bars":[{}],"next_page_token":null}""", false)]
    [InlineData("""{"symbol":"OTHER","bars":[],"next_page_token":null}""", false)]
    [InlineData("""{"message":"fixture-private"}""", false)]
    [InlineData("{}", false)]
    [InlineData("partial", false)]
    public async Task AlpacaAvailabilityChecksTheHistoricalResponseWithoutAnAccountRequest(string body, bool valid)
    {
        var targets = new List<string>();
        using var handler = new StubHttpMessageHandler(request =>
        {
            targets.Add($"{request.Method} {request.RequestUri!.GetLeftPart(UriPartial.Path)}");
            return body == "partial"
                ? Json("""{"symbol":"AAPL","bars":[],"next_page_token":null}""", HttpStatusCode.PartialContent)
                : Json(body);
        });
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("key", "secret", httpClient: http);
        (await provider.IsAvailableAsync()).Should().Be(valid);
        targets.Should().Equal("GET https://data.alpaca.markets/v2/stocks/AAPL/bars");
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
