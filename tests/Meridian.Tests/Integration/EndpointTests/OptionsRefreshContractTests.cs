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
using NSubstitute.ExceptionExtensions;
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
            "/api/options/chains/XYZ?expiration=2027-01-15&strikeRange=5", Json);
        cached!.Calls.Select(static c => c.Symbol).Should().Equal(refreshed.Calls.Select(static c => c.Symbol));
        cached.Calls.Should().OnlyContain(static quote => quote.Multiplier == 100
            && quote.Currency == "USD" && quote.InstrumentType == "EquityOption");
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
    public async Task ChainReads_WhenProviderReturnsNoChain_PreserveCompletedEmptyOutcome()
    {
        var provider = Substitute.For<IOptionsChainProvider>();
        provider.Capabilities.Returns(OptionsChainCapabilities.Basic with { DistinguishesEmptyFromUnavailable = true });
        provider.GetChainSnapshotAsync(Arg.Any<string>(), Arg.Any<DateOnly>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns((OptionChainSnapshot?)null);
        await using var app = await CreateAppAsync(provider);
        using var client = app.GetTestClient();

        using var read = await client.GetAsync("/api/options/chains/XYZ?expiration=2027-01-15&strikeRange=5");
        using var refresh = await client.PostAsJsonAsync(
            "/api/options/refresh",
            new OptionsRefreshRequest("XYZ", "2027-01-15", 5));

        foreach (var response in new[] { read, refresh })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            var body = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json);
            body!.Type.Should().Be("https://meridian.io/errors/options-acquisition");
            body.Extensions!["outcome"]!.ToString().Should().Be("Empty");
            body.Extensions["underlyingSymbol"]!.ToString().Should().Be("XYZ");
            body.Extensions["expiration"]!.ToString().Should().Be("2027-01-15");
            body.Extensions["strikeRange"]!.ToString().Should().Be("5");
            body.Detail.Should().Contain("acquisition completed");
        }
    }

    [Fact]
    public async Task CachedChains_WithoutAProviderAcquisition_DoNotClaimCompletedEmpty()
    {
        var provider = Substitute.For<IOptionsChainProvider>();
        await using var app = await CreateAppAsync(provider);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/api/options/chains/XYZ");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var body = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json);
        body!.Type.Should().Be("https://meridian.io/errors/not-found");
        body.Extensions.Should().NotContainKey("outcome");
        _ = provider.DidNotReceiveWithAnyArgs().GetChainSnapshotAsync(default!, default, default, default);
    }

    [Fact]
    public async Task CompletedEmptyRefresh_DoesNotResurrectPreviousChainOnNextRead()
    {
        var provider = Substitute.For<IOptionsChainProvider>();
        provider.Capabilities.Returns(OptionsChainCapabilities.Basic with { DistinguishesEmptyFromUnavailable = true });
        provider.GetChainSnapshotAsync("XYZ", Expiry, 5, Arg.Any<CancellationToken>())
            .Returns((OptionChainSnapshot?)null);
        await using var app = await CreateAppAsync(provider);
        var collector = app.Services.GetRequiredService<OptionDataCollector>();
        collector.OnChainSnapshot(CreateChain("XYZ"), 5);
        using var client = app.GetTestClient();

        using var refresh = await client.PostAsJsonAsync(
            "/api/options/refresh", new OptionsRefreshRequest("XYZ", "2027-01-15", 5));
        using var read = await client.GetAsync("/api/options/chains/XYZ?expiration=2027-01-15&strikeRange=5");

        foreach (var response in new[] { refresh, read })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            var body = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json);
            body!.Extensions!["outcome"]!.ToString().Should().Be("Empty");
        }
        collector.GetLatestChain("XYZ", Expiry, 5).Should().BeNull();
        _ = provider.Received(2).GetChainSnapshotAsync("XYZ", Expiry, 5, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyNullRefresh_WithoutAnEmptyOutcomeGuarantee_RemainsUnavailableAndPreservesChain(
        bool reportsLegacyCapabilities)
    {
        var provider = Substitute.For<IOptionsChainProvider>();
        if (reportsLegacyCapabilities)
            provider.Capabilities.Returns(OptionsChainCapabilities.Basic);
        provider.GetChainSnapshotAsync("XYZ", Expiry, 5, Arg.Any<CancellationToken>())
            .Returns((OptionChainSnapshot?)null);
        await using var app = await CreateAppAsync(provider);
        var collector = app.Services.GetRequiredService<OptionDataCollector>();
        var previous = CreateChain("XYZ");
        collector.OnChainSnapshot(previous, 5);
        using var client = app.GetTestClient();

        using var refresh = await client.PostAsJsonAsync(
            "/api/options/refresh", new OptionsRefreshRequest("XYZ", "2027-01-15", 5));

        refresh.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var problem = await refresh.Content.ReadFromJsonAsync<ErrorResponse>(Json);
        problem!.Extensions!["outcome"]!.ToString().Should().Be("Unavailable");
        collector.GetLatestChain("XYZ", Expiry, 5).Should().BeSameAs(previous);
        using var read = await client.GetAsync("/api/options/chains/XYZ?expiration=2027-01-15&strikeRange=5");
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        var retained = await read.Content.ReadFromJsonAsync<OptionsChainResponse>(Json);
        retained!.Calls.Select(static quote => quote.Symbol).Should().Equal(previous.Calls.Select(static quote => quote.Symbol));
        _ = provider.Received(1).GetChainSnapshotAsync("XYZ", Expiry, 5, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AlpacaProjection_PreservesNativeTimesDatedOpenInterestAndNonstandardMultiplier()
    {
        var observed = new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);
        var receipt = observed.AddMinutes(30);
        var provenance = new ProviderProvenanceSource("alpaca", null, "Paper", "Indicative options; IEX underlying",
            "Requested indicative feed accepted; scope not reported", "Indicative quotes and delayed trades");
        var quote = new OptionQuote(observed, "XYZ270115C00100000",
            new OptionContractSpec("XYZ", 100m, Expiry, OptionRight.Call, OptionStyle.European, 10),
            0m, 0, 2.6m, 10, 100m, OpenInterest: 0, Source: "alpaca")
        {
            Observation = new(receipt, provenance,
                new(observed.AddTicks(1_234_567), (observed.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100 + 123_456_789, "INDICATIVE")
                { SourceTimestampText = "2026-12-10T15:00:00.123456789Z", Feed = "indicative" },
                new(observed.AddSeconds(-2), null, "REAL-TIME") { Feed = "iex" },
                new(observed.AddMinutes(-15), null, "DELAYED") { Feed = "indicative" })
            {
                OpenInterestSourceDate = new(2026, 12, 9),
                ContractReceiptTimestamp = receipt.AddSeconds(-1)
            }
        };
        var chain = new OptionChainSnapshot(observed, "XYZ", 100m, Expiry, [100m], [quote], [], Source: "alpaca")
        { Observation = new(receipt, provenance, 1, 2) };
        var provider = Substitute.For<IOptionsChainProvider>();
        provider.ProviderId.Returns("alpaca");
        provider.GetChainSnapshotAsync("XYZ", Expiry, null, Arg.Any<CancellationToken>()).Returns(chain);
        await using var app = await CreateAppAsync(provider);
        using var client = app.GetTestClient();

        var result = await client.GetFromJsonAsync<OptionsChainResponse>(
            "/api/options/chains/XYZ?expiration=2027-01-15", Json);

        var projected = result!.Calls.Single();
        projected.Observation.Should().BeEquivalentTo(quote.Observation);
        projected.Observation!.OpenInterestSourceDate.Should().Be(new DateOnly(2026, 12, 9));
        projected.Observation.Quote.SourceTimestampText.Should().Be("2026-12-10T15:00:00.123456789Z");
        projected.Observation.IsIndicative.Should().BeTrue();
        projected.Observation.IsDelayed.Should().BeTrue();
        projected.Multiplier.Should().Be(10);
        projected.Style.Should().Be("European");
        projected.BidPrice.Should().Be(0m);
        projected.OpenInterest.Should().Be(0);
        projected.ImpliedVolatility.Should().BeNull();
        projected.Volume.Should().BeNull();
    }

    [Theory]
    [InlineData(OptionsDataOutcome.Unavailable, "Unavailable")]
    [InlineData(OptionsDataOutcome.Incomplete, "Incomplete")]
    public async Task ChainReads_FailedAcquisitionIsNotReportedAsEmpty(OptionsDataOutcome outcome, string label)
    {
        var provider = Substitute.For<IOptionsChainProvider>();
        provider.GetChainSnapshotAsync("XYZ", Expiry, null, Arg.Any<CancellationToken>())
            .ThrowsAsync(new OptionsDataUnavailableException(outcome, "synthetic-private-reason", 1));
        await using var app = await CreateAppAsync(provider);
        using var client = app.GetTestClient();

        using var read = await client.GetAsync("/api/options/chains/XYZ?expiration=2027-01-15");
        using var refresh = await client.PostAsJsonAsync("/api/options/refresh",
            new OptionsRefreshRequest("XYZ", "2027-01-15"));

        foreach (var response in new[] { read, refresh })
        {
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            var body = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json);
            body!.Extensions!["outcome"]!.ToString().Should().Be(label);
            body.Detail.Should().NotContain("synthetic-private-reason");
        }
        app.Services.GetRequiredService<OptionDataCollector>().GetLatestChain("XYZ", Expiry).Should().BeNull();
    }

    [Fact]
    public async Task ChainRead_DifferentStrikeRangeFetchesProviderInsteadOfReusingNarrowCache()
    {
        var provider = Substitute.For<IOptionsChainProvider>();
        var chain = CreateChain("XYZ");
        provider.GetChainSnapshotAsync("XYZ", Expiry, 10, Arg.Any<CancellationToken>()).Returns(chain);
        await using var app = await CreateAppAsync(provider);
        app.Services.GetRequiredService<OptionDataCollector>().OnChainSnapshot(chain, 2);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/api/options/chains/XYZ?expiration=2027-01-15&strikeRange=10");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _ = provider.Received(1).GetChainSnapshotAsync("XYZ", Expiry, 10, Arg.Any<CancellationToken>());
        app.Services.GetRequiredService<OptionDataCollector>().GetLatestChain("XYZ", Expiry, 2).Should().BeNull();
        app.Services.GetRequiredService<OptionDataCollector>().GetLatestChain("XYZ", Expiry, 10).Should().BeSameAs(chain);
    }

    [Theory]
    [InlineData(OptionsDataOutcome.Unavailable, "/api/options/expirations/XYZ")]
    [InlineData(OptionsDataOutcome.Incomplete, "/api/options/expirations/XYZ")]
    [InlineData(OptionsDataOutcome.Unavailable, "/api/options/strikes/XYZ/2027-01-15")]
    [InlineData(OptionsDataOutcome.Incomplete, "/api/options/strikes/XYZ/2027-01-15")]
    public async Task ListingReads_FailedAcquisitionReturns503InsteadOfEmpty(OptionsDataOutcome outcome, string route)
    {
        var provider = Substitute.For<IOptionsChainProvider>();
        provider.GetExpirationsAsync("XYZ", Arg.Any<CancellationToken>())
            .ThrowsAsync(new OptionsDataUnavailableException(outcome, "synthetic-reason", 1));
        provider.GetStrikesAsync("XYZ", Expiry, Arg.Any<CancellationToken>())
            .ThrowsAsync(new OptionsDataUnavailableException(outcome, "synthetic-reason", 1));
        await using var app = await CreateAppAsync(provider);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(route);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var body = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json);
        body!.Extensions!["outcome"]!.ToString().Should().Be(outcome.ToString());
        body.Detail.Should().NotContain("synthetic-reason");
    }

    [Theory]
    [InlineData("/api/options/expirations/XYZ", "expirations")]
    [InlineData("/api/options/strikes/XYZ/2027-01-15", "strikes")]
    public async Task ListingReads_CompletedEmptyResultRetains200EmptyPopulation(string route, string property)
    {
        var provider = Substitute.For<IOptionsChainProvider>();
        provider.Capabilities.Returns(OptionsChainCapabilities.Basic with { DistinguishesEmptyFromUnavailable = true });
        provider.GetExpirationsAsync("XYZ", Arg.Any<CancellationToken>()).Returns(Array.Empty<DateOnly>());
        provider.GetStrikesAsync("XYZ", Expiry, Arg.Any<CancellationToken>()).Returns(Array.Empty<decimal>());
        await using var app = await CreateAppAsync(provider);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(route);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty(property).GetArrayLength().Should().Be(0);
        body.RootElement.GetProperty("count").GetInt32().Should().Be(0);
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
