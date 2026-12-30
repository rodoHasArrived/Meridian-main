using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Identity.Auth;
using Xunit;

namespace Meridian.Tests.Integration.EndpointTests;

/// <summary>
/// Integration tests for live data endpoints (/api/data/*).
/// These endpoints expose real-time trade, quote, and order book data.
/// </summary>
[Trait("Category", "Integration")]
public sealed class LiveDataEndpointTests : IDisposable, IClassFixture<EndpointTestFixture>
{
    // W9-GOV-008: the /api/data reads serve live market data and now require ViewMarketData, the
    // same permission the workstation quote stream carries -- the REST routes are the stream's
    // polling fallback, so leaving them open would have made that gate bypassable.
    private readonly HttpClient _client;

    public LiveDataEndpointTests(EndpointTestFixture fixture)
    {
        _client = fixture.CreatePermittedClient(UserPermission.ViewMarketData, UserPermission.ViewDiagnostics);
    }

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task DataHealth_ReturnsJson()
    {
        var response = await _client.GetAsync("/api/data/health");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
    }

    [Theory]
    [InlineData("trades")]
    [InlineData("quotes")]
    [InlineData("orderbook")]
    public async Task LiveRead_UsesTheSamePairAsTheSnapshotQuery(string endpoint)
    {
        var response = await _client.GetAsync($"/api/data/{endpoint}/SYN%2FUSD");
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        payload.RootElement.GetProperty("symbol").GetString().Should().Be("SYN/USD");
    }

    [Theory]
    [InlineData(Meridian.Contracts.Api.UiApiRoutes.DataBbo)]
    [InlineData(Meridian.Contracts.Api.UiApiRoutes.DataOrderflow)]
    public async Task MissingPair_UsesOneEncodedSegmentAndIdentifiesTheMarketInTheReply(string template)
    {
        var path = Meridian.Contracts.Api.UiApiRoutes.WithParam(template, "symbol", "SYN/USD");
        path.Should().EndWith("/SYN%2FUSD");
        var response = await _client.GetAsync(path);
        response.StatusCode.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.ServiceUnavailable);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        payload.RootElement.GetProperty("symbol").GetString().Should().Be("SYN/USD");
    }

    [Theory]
    [InlineData("/api/data/trades/SPY")]
    [InlineData("/api/data/quotes/SPY")]
    [InlineData("/api/data/orderbook/SPY")]
    [InlineData("/api/data/l3-orderbook/SPY")]
    public async Task DataEndpoint_ForConfiguredSymbol_ReturnsJsonOrServiceUnavailable(string url)
    {
        var response = await _client.GetAsync(url);

        // These return 200 with data or 503 if no live provider is connected
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);
    }

    [Theory]
    [InlineData("/api/data/bbo/SPY")]
    [InlineData("/api/data/orderflow/SPY")]
    public async Task DataEndpoint_ForOptionalData_ReturnsValidStatusCode(string url)
    {
        var response = await _client.GetAsync(url);

        // BBO and order flow return 200, 404, or 503 depending on data availability
        ((int)response.StatusCode).Should().BeOneOf(200, 404, 503);
    }

    [Fact]
    public async Task Trades_ReturnsJsonContentType_WhenOk()
    {
        var response = await _client.GetAsync("/api/data/trades/SPY");

        if (response.StatusCode == HttpStatusCode.OK)
        {
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        }
    }

    [Fact]
    public async Task QuotesSnapshot_ReturnsJsonOrServiceUnavailable()
    {
        var response = await _client.GetAsync("/api/data/quotes-snapshot");

        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);

        if (response.StatusCode == HttpStatusCode.OK)
        {
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");

            await using var stream = await response.Content.ReadAsStreamAsync();
            using var doc = await JsonDocument.ParseAsync(stream);
            doc.RootElement.TryGetProperty("count", out _).Should().BeTrue();
            doc.RootElement.TryGetProperty("quotes", out var quotes).Should().BeTrue();
            quotes.ValueKind.Should().Be(JsonValueKind.Array);
        }
    }

    [Fact]
    public async Task QuotesSnapshot_WithSymbolsFilter_ReturnsValidStatusCode()
    {
        var response = await _client.GetAsync("/api/data/quotes-snapshot?symbols=SPY,AAPL");

        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);
    }
}
