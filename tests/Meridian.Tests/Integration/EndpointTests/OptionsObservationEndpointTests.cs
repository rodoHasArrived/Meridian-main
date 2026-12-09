using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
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
/// The options explorer must receive missing quote sides and separate delayed-underlying
/// evidence through provider routing, the collector, and the public chain and quote DTOs.
/// </summary>
public sealed class OptionsObservationEndpointTests
{
    [Fact]
    public async Task Scenario_DelayedUnderlyingAndMissingBid_ExplorerResponsesPreserveSourceEvidence()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cancellation.Token;
        var observedAt = new DateTimeOffset(2026, 12, 9, 16, 0, 0, TimeSpan.Zero);
        var expiry = new DateOnly(2027, 1, 15);
        var observation = new OptionObservationProvenance(
            observedAt.AddSeconds(2),
            Quote: new OptionComponentObservation(observedAt, 1796832000000000123L, "REAL-TIME"),
            Underlying: new OptionComponentObservation(observedAt.AddMinutes(-15), 1796831100000000000L, "DELAYED"));
        var quote = new OptionQuote(observedAt, "O:XYZ270115C00105000",
            new OptionContractSpec("XYZ", 105m, expiry, OptionRight.Call),
            null, null, 2.2m, null, 100m, Source: "polygon")
        { Observation = observation };
        var snapshot = new OptionChainSnapshot(observedAt, "XYZ", 100m, expiry,
            new[] { 105m }, new[] { quote }, Array.Empty<OptionQuote>())
        {
            Observation = new OptionObservationProvenance(observation.RetrievedAt, Underlying: observation.Underlying)
        };
        var provider = Substitute.For<IOptionsChainProvider>();
        provider.GetChainSnapshotAsync("XYZ", expiry, 5, Arg.Any<CancellationToken>()).Returns(snapshot);
        await using var app = await CreateAppAsync(provider, ct);
        using var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            "/api/options/refresh", new OptionsRefreshRequest("XYZ", "2027-01-15", 5), ct);
        response.EnsureSuccessStatusCode();
        var chain = (await response.Content.ReadFromJsonAsync<OptionsChainResponse>(cancellationToken: ct))!;
        var dto = chain.Calls.Should().ContainSingle().Subject;

        dto.BidPrice.Should().BeNull();
        dto.BidSize.Should().BeNull();
        dto.AskPrice.Should().Be(2.2m);
        dto.AskSize.Should().BeNull();
        dto.Spread.Should().BeNull();
        dto.MidPrice.Should().BeNull();
        dto.Observation.Should().Be(observation);
        chain.Observation.Should().Be(snapshot.Observation);

        // The collector's quote callback is separate from its chain callback.
        app.Services.GetRequiredService<OptionDataCollector>().OnOptionQuote(quote);
        var quotes = (await client.GetFromJsonAsync<List<OptionQuoteDto>>("/api/options/quotes/XYZ", ct))!;
        quotes.Should().ContainSingle().Subject.Observation.Should().Be(observation);
    }

    private static async Task<WebApplication> CreateAppAsync(IOptionsChainProvider provider, CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        var collector = new OptionDataCollector(new TestMarketEventPublisher());
        var health = Substitute.For<IProviderConnectionHealthSource>();
        health.GetHealthAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new ProviderConnectionHealthSnapshot(call.ArgAt<string>(0), call.ArgAt<string>(1), true, "healthy"));
        builder.Services.AddSingleton(collector);
        builder.Services.AddSingleton(new OptionsChainService(
            collector, NullLogger<OptionsChainService>.Instance, health, new[] { provider }));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "synthetic-options-viewer";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ViewMarketData;
            await next();
        });
        app.MapOptionsEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync(ct);
        return app;
    }
}
