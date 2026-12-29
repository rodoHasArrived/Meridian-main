using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Contracts.ReferenceRates;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.NewYorkFed;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

[Collection("Sequential")]
public sealed class ReferenceRateEndpointsTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [Fact]
    public async Task Sources_ListEachPublisherWithWhatItOffers()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewLedgerReports, new SyntheticFxSource());

        var sources = await app.GetTestClient().GetFromJsonAsync<List<ReferenceRateSourceDto>>("/api/reference-rates/sources", Json);

        sources!.Select(static s => (s.Name, s.Kind, s.RequiresCredential)).Should().Equal(
            ("nyfed", ReferenceRateSourceKind.InterestRateFixings, false),
            ("ecb", ReferenceRateSourceKind.ExchangeRateFixings, false));
        sources[0].Series.Should().Contain(static s => s.SeriesId == "SOFR" && s.Unit == "Percent" && s.Currency == "USD");
        sources[1].BaseCurrency.Should().Be("EUR");
    }

    [Fact]
    public async Task Resolve_DerivesTheCrossRateForTheDate_OverHttp()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewLedgerReports, new SyntheticFxSource());

        var result = await app.GetTestClient().GetFromJsonAsync<ReferenceFxResolutionDto>(
            "/api/reference-rates/fx/resolve?source=ecb&from=GBP&to=USD&date=2026-11-30", Json);

        result!.Status.Should().Be(ReferenceFxResolutionStatus.Resolved);
        result.RateText.Should().Be("1.3048269254");
    }

    [Fact]
    public async Task Resolve_ReportsAnUnreadablePublisherAsAConflict_AndRefusesCallersWithoutAReadPermission()
    {
        await using var failing = await CreateAppAsync(UserPermission.ViewLedgerReports, new SyntheticFxSource { Fail = true });
        (await failing.GetTestClient().GetAsync("/api/reference-rates/fx/resolve?source=ecb&from=GBP&to=USD&date=2026-11-30"))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);

        await using var unauthorized = await CreateAppAsync(UserPermission.ViewMarketData, new SyntheticFxSource());
        (await unauthorized.GetTestClient().GetAsync("/api/reference-rates/fx/resolve?source=ecb&from=GBP&to=USD&date=2026-11-30"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task SecondPublisher_IsListedWithItsOwnTerms_AndIsNeverChosenForACallerThatNamesNone()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewLedgerReports, new SyntheticFxSource(),
            new SyntheticFxSource { Name = "acme-bank" });
        var client = app.GetTestClient();

        var sources = await client.GetFromJsonAsync<List<ReferenceRateSourceDto>>("/api/reference-rates/sources", Json);
        sources!.Where(static s => s.Kind == ReferenceRateSourceKind.ExchangeRateFixings).Select(static s => s.Name).Should().Equal("acme-bank", "ecb");

        var unnamed = await client.GetAsync("/api/reference-rates/fx/resolve?from=GBP&to=USD&date=2026-11-30");
        unnamed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await unnamed.Content.ReadAsStringAsync()).Should().Contain("acme-bank, ecb");
        (await client.GetFromJsonAsync<ReferenceFxResolutionDto>(
            "/api/reference-rates/fx/resolve?source=acme-bank&from=GBP&to=USD&date=2026-11-30", Json))!.Status
            .Should().Be(ReferenceFxResolutionStatus.Resolved);
    }

    private static async Task<WebApplication> CreateAppAsync(UserPermission permissions, params IReferenceFxFixingSource[] fx)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<ISecurityRateObservationProvider>(new NewYorkFedReferenceRateProvider(new HttpClient(new RefusingHandler())));
        foreach (var source in fx)
            builder.Services.AddSingleton(source);
        builder.Services.AddMutationRateLimiter(forceEnable: false);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "integration-user";
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "integration-user")], "test-session"));
            context.Items[LoginSessionMiddleware.CurrentUserRoleKey] = UserRole.Admin;
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            await next();
        });
        app.UseRateLimiter();
        app.MapReferenceRateEndpoints(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        await app.StartAsync();
        return app;
    }

    private sealed class RefusingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("No publisher is contacted in these tests.");
    }

    private sealed class SyntheticFxSource : IReferenceFxFixingSource
    {
        public bool Fail { get; init; }
        public string Name { get; init; } = "ecb";
        public string DisplayName => "Synthetic ECB";
        public string BaseCurrency => "EUR";

        public Task<ReferenceFxFixingBatch> GetFixingsAsync(IReadOnlyCollection<string> quoteCurrencies, DateOnly from, DateOnly to, CancellationToken ct = default)
        {
            if (Fail)
                throw new HttpRequestException("offline");
            var monday = new DateOnly(2026, 11, 30);
            ReferenceFxFixingDto Fix(string currency, decimal rate) =>
                new("ecb", "EUR", currency, monday, rate, rate.ToString(System.Globalization.CultureInfo.InvariantCulture), $"EXR.D.{currency}.EUR.SP00.A", null);
            return Task.FromResult(new ReferenceFxFixingBatch("ecb", "EUR", from, to, [Fix("USD", 1.0894m), Fix("GBP", 0.8349m)], 0,
                DateTimeOffset.UnixEpoch, new string('c', 64)));
        }
    }
}
