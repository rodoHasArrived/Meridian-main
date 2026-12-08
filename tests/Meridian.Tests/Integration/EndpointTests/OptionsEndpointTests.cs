using Meridian.Identity.Auth;
using System.Net;
using FluentAssertions;
using Xunit;

namespace Meridian.Tests.Integration.EndpointTests;

/// <summary>
/// Integration tests for options/derivatives endpoints (/api/options/*).
/// These endpoints expose option chain, quote, greeks, and summary data.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OptionsEndpointTests : IClassFixture<EndpointTestFixture>
{
    private readonly HttpClient _client;

    public OptionsEndpointTests(EndpointTestFixture fixture)
    {
        // Options refresh pulls an option-chain snapshot through to the caller and requires ViewMarketData (W9-GOV-008).
        _client = fixture.CreatePermittedClient(UserPermission.ViewMarketData);
    }

    [Theory]
    [InlineData("/api/options/expirations/AAPL")]
    [InlineData("/api/options/expirations/SPY")]
    public async Task OptionsExpirations_ReturnsJsonOrServiceUnavailable(string url)
    {
        var response = await _client.GetAsync(url);

        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);

        if (response.StatusCode == HttpStatusCode.OK)
        {
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        }
    }

    [Fact]
    public async Task OptionsStrikes_WithValidExpiration_ReturnsJsonOrServiceUnavailable()
    {
        var response = await _client.GetAsync("/api/options/strikes/AAPL/2026-03-21");

        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task OptionsStrikes_WithInvalidExpiration_ReturnsBadRequest()
    {
        var response = await _client.GetAsync("/api/options/strikes/AAPL/not-a-date");

        // Should return 400 for invalid date, or 503 if service not available
        ((int)response.StatusCode).Should().BeOneOf(400, 503);
    }

    [Theory]
    [InlineData("/api/options/chains/AAPL")]
    [InlineData("/api/options/chains/SPY?expiration=2026-03-21")]
    public async Task OptionsChains_ReturnsValidStatusCode(string url)
    {
        var response = await _client.GetAsync(url);

        // 200 with data, 404 no data, or 503 service unavailable
        ((int)response.StatusCode).Should().BeOneOf(200, 404, 503);
    }

    [Fact]
    public async Task OptionsChains_WithInvalidExpiration_ReturnsBadRequest()
    {
        var response = await _client.GetAsync("/api/options/chains/AAPL?expiration=invalid");

        // Should return 400 for invalid date, or 503 if service not available
        ((int)response.StatusCode).Should().BeOneOf(400, 503);
    }

    [Fact]
    public async Task OptionsQuotesByUnderlying_ReturnsJsonOrServiceUnavailable()
    {
        var response = await _client.GetAsync("/api/options/quotes/AAPL");

        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);

        if (response.StatusCode == HttpStatusCode.OK)
        {
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        }
    }

    [Fact]
    public async Task OptionsSummary_ReturnsJsonOrServiceUnavailable()
    {
        var response = await _client.GetAsync("/api/options/summary");

        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);

        if (response.StatusCode == HttpStatusCode.OK)
        {
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        }
    }

    [Fact]
    public async Task OptionsTrackedUnderlyings_ReturnsJsonOrServiceUnavailable()
    {
        var response = await _client.GetAsync("/api/options/underlyings");

        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);

        if (response.StatusCode == HttpStatusCode.OK)
        {
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        }
    }

    [Fact]
    public async Task OptionsRefresh_Post_ReturnsValidStatusCode()
    {
        var content = new StringContent(
            "{\"underlyingSymbol\":\"AAPL\",\"expiration\":\"2026-03-21\"}",
            System.Text.Encoding.UTF8,
            "application/json");

        var response = await _client.PostAsync("/api/options/refresh", content);

        // 200 chain, 400 invalid input, 404 provider returned no chain (never 200 with a null body),
        // or 503 service unavailable.
        ((int)response.StatusCode).Should().BeOneOf(200, 400, 404, 503);
        if (response.StatusCode == HttpStatusCode.OK)
            (await response.Content.ReadAsStringAsync()).Should().NotBe("null");
    }
}
