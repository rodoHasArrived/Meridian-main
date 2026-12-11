using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Domain.Collectors;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Instruments.Options;
using Meridian.ProviderSdk;
using Meridian.Tests.TestHelpers;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Integration.EndpointTests;

/// <summary>
/// The browser chain explorer and <see cref="UiApiClient.RefreshOptionsChainAsync"/> both read
/// POST /api/options/refresh as an <see cref="OptionsChainResponse"/>, the same shape GET
/// /api/options/chains returns. These tests pin that contract against a synthetic provider.
/// </summary>
public sealed class OptionsRefreshContractTests
{
    private static readonly DateOnly Expiry = new(2027, 1, 15);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Refresh_ReturnsSameFlatChainShapeAsChainsRoute()
    {
        var provider = Substitute.For<IOptionsChainProvider>();
        provider.GetChainSnapshotAsync("XYZ", Expiry, 5, Arg.Any<CancellationToken>()).Returns(CreateChain("XYZ"));
        await using var app = await CreateAppAsync(provider);
        using var client = app.GetTestClient();

        var response = await client.PostAsJsonAsync(
            "/api/options/refresh",
            new OptionsRefreshRequest("XYZ", "2027-01-15", 5));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var refreshed = await response.Content.ReadFromJsonAsync<OptionsChainResponse>(Json);
        refreshed.Should().NotBeNull();
        refreshed!.UnderlyingSymbol.Should().Be("XYZ");
        refreshed.Expiration.Should().Be(Expiry);
        refreshed.Calls.Should().HaveCount(2);
        refreshed.Calls.Select(static c => c.Strike).Should().Equal(95m, 105m);
        refreshed.Calls.Should().OnlyContain(static c => c.Right == "Call");
        refreshed.Puts.Should().OnlyContain(static c => c.Right == "Put");
        refreshed.TotalContracts.Should().Be(4);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("observation",
            "older providers without retained observation evidence keep their existing JSON shape");

        // The refreshed chain is now served from cache by the read route with the same shape.
        var cached = await client.GetFromJsonAsync<OptionsChainResponse>(
            "/api/options/chains/XYZ?expiration=2027-01-15", Json);
        cached!.Calls.Select(static c => c.Symbol).Should().Equal(refreshed.Calls.Select(static c => c.Symbol));
    }

    [Fact]
    public async Task OptionsRoutes_PreserveIndependentFeedFreshnessAndSourceObservationTimes()
    {
        var timestamp = new DateTimeOffset(2026, 12, 9, 17, 0, 0, TimeSpan.Zero);
        var quoteNanoseconds = (timestamp.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100 + 17;
        var underlyingNanoseconds = quoteNanoseconds - 900_000_000_000;
        var receipt = timestamp.AddSeconds(1);
        var provenance = new ProviderProvenanceSource("polygon", null, "Unknown",
            "Quote: REAL-TIME; Underlying: DELAYED", "Entitlement not reported",
            "Source-timestamped options observations; collection is not atomic",
            StaleResponses: 1, StaleResponsesAccepted: 1);
        var quote = new OptionQuote(timestamp, "O:XYZ270115C00100000",
            new OptionContractSpec("XYZ", 100m, Expiry, OptionRight.Call),
            2.5m, 50, 2.6m, 60, 100m, Source: "polygon")
        {
            Observation = new(receipt, provenance,
                new(timestamp, quoteNanoseconds, "REAL-TIME"),
                new(timestamp.AddMinutes(-15), underlyingNanoseconds, "DELAYED"))
        };
        var chain = new OptionChainSnapshot(timestamp, "XYZ", 100m, Expiry, [100m], [quote], [], Source: "polygon")
        {
            Observation = new(receipt, provenance, 2, 3)
        };
        var provider = Substitute.For<IOptionsChainProvider>();
        provider.ProviderId.Returns("polygon");
        provider.GetChainSnapshotAsync("XYZ", Expiry, null, Arg.Any<CancellationToken>()).Returns(chain);
        await using var app = await CreateAppAsync(provider);
        using var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            "/api/options/refresh", new OptionsRefreshRequest("XYZ", "2027-01-15"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var refreshed = await response.Content.ReadFromJsonAsync<OptionsChainResponse>(Json);
        refreshed!.Observation.Should().BeEquivalentTo(chain.Observation);
        refreshed.Calls.Single().Observation.Should().BeEquivalentTo(quote.Observation);
        refreshed.Calls.Single().Observation!.Underlying.Timeframe.Should().Be("DELAYED");
        refreshed.Calls.Single().Observation!.Quote.TimestampNanoseconds.Should().Be(quoteNanoseconds);

        var cached = await client.GetFromJsonAsync<OptionsChainResponse>(
            "/api/options/chains/XYZ?expiration=2027-01-15", Json);
        cached!.Observation.Should().BeEquivalentTo(chain.Observation);
        cached.Calls.Single().Observation.Should().BeEquivalentTo(quote.Observation);

        app.Services.GetRequiredService<OptionDataCollector>().OnOptionQuote(quote);
        var quotes = await client.GetFromJsonAsync<List<OptionQuoteDto>>("/api/options/quotes/XYZ", Json);
        quotes.Should().ContainSingle().Which.Observation.Should().BeEquivalentTo(quote.Observation);
    }

    [Fact]
    public async Task Refresh_WhenProviderReturnsNoChain_ReturnsNotFoundInsteadOfNullBody()
    {
        var provider = Substitute.For<IOptionsChainProvider>();
        provider.GetChainSnapshotAsync(Arg.Any<string>(), Arg.Any<DateOnly>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns((OptionChainSnapshot?)null);
        await using var app = await CreateAppAsync(provider);
        using var client = app.GetTestClient();

        var response = await client.PostAsJsonAsync(
            "/api/options/refresh",
            new OptionsRefreshRequest("XYZ", "2027-01-15"));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Refresh_WithoutProvider_ExplainsUnavailability()
    {
        await using var app = await CreateAppAsync(provider: null);
        using var client = app.GetTestClient();

        var response = await client.PostAsJsonAsync(
            "/api/options/refresh",
            new OptionsRefreshRequest("XYZ", "2027-01-15"));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).Should().Contain("No options chain provider configured");
    }

    [Fact]
    public async Task Refresh_WithoutMarketDataPermission_IsRefused()
    {
        var provider = Substitute.For<IOptionsChainProvider>();
        await using var app = await CreateAppAsync(provider, UserPermission.None);
        using var client = app.GetTestClient();

        var response = await client.PostAsJsonAsync(
            "/api/options/refresh",
            new OptionsRefreshRequest("XYZ", "2027-01-15"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _ = provider.DidNotReceiveWithAnyArgs().GetChainSnapshotAsync(default!, default, default, default);
    }

    private static async Task<WebApplication> CreateAppAsync(
        IOptionsChainProvider? provider,
        UserPermission permissions = UserPermission.ViewMarketData)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var health = Substitute.For<IProviderConnectionHealthSource>();
        health.GetHealthAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new ProviderConnectionHealthSnapshot(call.ArgAt<string>(0), call.ArgAt<string>(1), IsHealthy: true, Status: "healthy"));
        builder.Services.AddSingleton(collector);
        builder.Services.AddSingleton(new OptionsChainService(
            collector,
            NullLogger<OptionsChainService>.Instance,
            health,
            provider is null ? Array.Empty<IOptionsChainProvider>() : new[] { provider }));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "options-viewer";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            await next();
        });
        app.MapOptionsEndpoints(Json);
        await app.StartAsync();
        return app;
    }

    private static OptionChainSnapshot CreateChain(string underlying)
    {
        var strikes = new[] { 95m, 105m };
        var calls = strikes.Select(strike => new OptionQuote(
            DateTimeOffset.UtcNow, $"{underlying}C{strike}",
            new OptionContractSpec(underlying, strike, Expiry, OptionRight.Call, OptionStyle.American, 100, "SMART", "USD"),
            2.5m, 50, 2.6m, 60, 100m)).ToList();
        var puts = strikes.Select(strike => new OptionQuote(
            DateTimeOffset.UtcNow, $"{underlying}P{strike}",
            new OptionContractSpec(underlying, strike, Expiry, OptionRight.Put, OptionStyle.American, 100, "SMART", "USD"),
            1.5m, 40, 1.6m, 50, 100m)).ToList();
        return new OptionChainSnapshot(DateTimeOffset.UtcNow, underlying, 100m, Expiry, strikes, calls, puts);
    }
}
