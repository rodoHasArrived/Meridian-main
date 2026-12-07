using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Two funds run momentum and hedging strategies over overlapping symbols. A portfolio manager scoped
/// to one fund groups its exposure into Core / Satellite / Hedge sleeves, previews moving a name
/// between sleeves, then saves. Guards against: a grouping revaluing exposure or changing its totals,
/// a grouping leaking the other fund's holdings, a preview that saves, and a shared grouping being
/// changed without config authority.
/// </summary>
public sealed class AnalyticalClassificationEndpointsTests : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Guid GrowthFund = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid OtherFund = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("meridian-classification-endpoints-");
    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        _root.Delete(recursive: true);
    }

    private static IReadOnlyList<AggregatedPosition> Book() =>
    [
        Position("AAPL", Contribution(GrowthFund, 100m, 190m)),
        Position("NVDA", Contribution(GrowthFund, 50m, 120m), Contribution(OtherFund, 1_000m, 120m)),
        Position("SPY", Contribution(GrowthFund, -20m, 500m)),
        // Equity options: one contract stands for 100 shares, as the risk snapshot values it.
        Position("TSLA250117C00300000", Contribution(GrowthFund, 2m, 12.5m, multiplier: 100m)),
        Position("XOM", Contribution(OtherFund, 400m, 110m))
    ];

    private static AggregatedPosition Position(string symbol, params RunPositionContribution[] contributions) => new(
        symbol,
        contributions.Sum(static c => c.Quantity),
        contributions.Where(static c => c.Quantity > 0).Sum(static c => c.Quantity),
        contributions.Where(static c => c.Quantity < 0).Sum(static c => -c.Quantity),
        contributions[0].CostBasis,
        0m,
        contributions);

    private static RunPositionContribution Contribution(Guid fund, decimal quantity, decimal cost, decimal multiplier = 1m) =>
        new($"run-{fund:N}", fund.ToString("D"), quantity, cost, 0m, multiplier);

    private async Task<HttpClient> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new AnalyticalClassificationStore(_root.FullName));
        builder.Services.AddSingleton<IAggregatePortfolioService>(new FixedBook(Book()));
        builder.Services.AddSingleton<IScopedAuthorizationService>(new SingleFundAuthorization(GrowthFund));
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            var permissions = UserPermission.ViewTrades;
            if (context.Request.Headers.ContainsKey("Can-Modify-Config"))
                permissions |= UserPermission.ModifyConfig;
            if (context.Request.Headers.ContainsKey("No-Trade-Read"))
                permissions = UserPermission.ViewMarketData;
            context.Items[LoginSessionMiddleware.CurrentUserKey] =
                context.Request.Headers.TryGetValue("Actor", out var actor) ? actor.ToString() : "pm@example.test";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            await next();
        });
        _app.MapAnalyticalClassificationEndpoints(Json);
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private static CreateAnalyticalClassificationRequest Sleeves(string scope = AnalyticalClassificationScopes.Personal) => new(
        "Growth fund sleeves", null, scope, ["Core", "Satellite", "Hedge"],
        [new("AAPL", "Core"), new("NVDA", "Satellite"), new("SPY", "Hedge"), new("META", "Satellite")]);

    private static string Route(string template, string schemeId) => template.Replace("{schemeId}", schemeId);

    [Fact]
    public async Task SleevesGroupOnlyTheCallersFundExposure_AndKeepTheUngroupedTotals()
    {
        var client = await StartAsync();
        var created = await client.PostAsJsonAsync(UiApiRoutes.PortfolioClassifications, Sleeves(), Json);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var scheme = (await created.Content.ReadFromJsonAsync<AnalyticalClassificationSchemeDto>(Json))!;

        var report = (await client.GetFromJsonAsync<ClassifiedExposureReportDto>(
            Route(UiApiRoutes.PortfolioClassifiedExposure, scheme.SchemeId), Json))!;

        report.SchemeRevision.Should().Be(1, "the revision used is retained with the result");
        report.Buckets.Select(static b => b.Bucket).Should().Equal("Core", "Satellite", "Hedge", "Unclassified");
        var bucket = report.Buckets.ToDictionary(static b => b.Bucket);
        bucket["Core"].GrossExposure.Should().Be(19_000m);
        bucket["Satellite"].GrossExposure.Should().Be(6_000m, "only the growth fund's 50 NVDA are readable; the other fund's 1,000 are not");
        bucket["Hedge"].ShortExposure.Should().Be(10_000m);
        bucket["Hedge"].NetExposure.Should().Be(-10_000m);
        bucket["Unclassified"].Symbols.Should().Equal("TSLA250117C00300000");
        bucket["Unclassified"].GrossExposure.Should().Be(2_500m, "2 contracts x $12.50 x 100 multiplier");
        report.Buckets.SelectMany(static b => b.Symbols).Should().NotContain("XOM");
        report.AssignedSymbolsNotHeld.Should().Equal("META");

        var scoped = await WorkstationEndpoints.FilterToAuthorizedAccountsAsync(ScopedContext(), Book());
        var ungrouped = WorkstationEndpoints.BuildExposureReport(scoped);
        report.GrossExposure.Should().Be(ungrouped.GrossExposure).And.Be(37_500m);
        report.NetExposure.Should().Be(ungrouped.NetExposure);
        report.Buckets.Sum(static b => b.ShareOfGross).Should().BeApproximately(1m, 0.00001m);
    }

    [Fact]
    public async Task PreviewShowsTheMoveWithoutSaving_ThenTheSaveReachesTheGrouping()
    {
        var client = await StartAsync();
        var scheme = (await (await client.PostAsJsonAsync(UiApiRoutes.PortfolioClassifications, Sleeves(), Json))
            .Content.ReadFromJsonAsync<AnalyticalClassificationSchemeDto>(Json))!;
        var proposal = new UpdateAnalyticalClassificationRequest(1, "Growth fund sleeves", null, ["Core", "Satellite", "Hedge"],
            [new("AAPL", "Core"), new("NVDA", "Core"), new("SPY", "Hedge")]);

        var preview = (await (await client.PostAsJsonAsync(Route(UiApiRoutes.PortfolioClassificationPreview, scheme.SchemeId), proposal, Json))
            .Content.ReadFromJsonAsync<ClassificationChangePreviewDto>(Json))!;
        var stillCurrent = (await client.GetFromJsonAsync<ClassifiedExposureReportDto>(
            Route(UiApiRoutes.PortfolioClassifiedExposure, scheme.SchemeId), Json))!;

        preview.RevisionConflict.Should().BeFalse();
        preview.HeldSymbolMoves.Should().Equal(new ClassificationSymbolMoveDto("NVDA", "Satellite", "Core", 6_000m));
        preview.After.Buckets.Single(static b => b.Bucket == "Core").GrossExposure.Should().Be(25_000m);
        preview.After.GrossExposure.Should().Be(preview.Before.GrossExposure);
        preview.Unresolved.Should().Contain(note => note.StartsWith("Covers only the positions you can read now"));
        stillCurrent.SchemeRevision.Should().Be(1, "a preview saves nothing");
        stillCurrent.Buckets.Single(static b => b.Bucket == "Satellite").Symbols.Should().Equal("NVDA");

        var saved = await client.PutAsJsonAsync(Route(UiApiRoutes.PortfolioClassificationById, scheme.SchemeId), proposal, Json);
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = (await client.GetFromJsonAsync<ClassifiedExposureReportDto>(
            Route(UiApiRoutes.PortfolioClassifiedExposure, scheme.SchemeId), Json))!;
        after.SchemeRevision.Should().Be(2);
        after.Buckets.Single(static b => b.Bucket == "Core").Symbols.Should().Equal("AAPL", "NVDA");

        var stale = await client.PutAsJsonAsync(Route(UiApiRoutes.PortfolioClassificationById, scheme.SchemeId), proposal with { Buckets = ["Core", "Hedge"] }, Json);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.Content.ReadAsStringAsync()).Should().Contain("stale_revision");
    }

    [Fact]
    public async Task SharedSleevesNeedConfigAuthority_AndPersonalOnesStayPrivate()
    {
        var client = await StartAsync();

        var refused = await client.PostAsJsonAsync(UiApiRoutes.PortfolioClassifications, Sleeves(AnalyticalClassificationScopes.Shared), Json);
        var personal = (await (await client.PostAsJsonAsync(UiApiRoutes.PortfolioClassifications, Sleeves(), Json))
            .Content.ReadFromJsonAsync<AnalyticalClassificationSchemeDto>(Json))!;
        using var analystRead = new HttpRequestMessage(HttpMethod.Get, Route(UiApiRoutes.PortfolioClassifiedExposure, personal.SchemeId));
        analystRead.Headers.Add("Actor", "analyst@example.test");
        var analyst = await client.SendAsync(analystRead);
        using var noTradeRead = new HttpRequestMessage(HttpMethod.Get, UiApiRoutes.PortfolioClassifications);
        noTradeRead.Headers.Add("No-Trade-Read", "1");
        var withoutTradeRead = await client.SendAsync(noTradeRead);

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        analyst.StatusCode.Should().Be(HttpStatusCode.NotFound, "another user's personal grouping is not disclosed");
        withoutTradeRead.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task InvalidSleeves_AreRefusedWithEveryProblemListed()
    {
        var client = await StartAsync();

        var response = await client.PostAsJsonAsync(UiApiRoutes.PortfolioClassifications,
            Sleeves() with { Name = "Asset class", Assignments = [new("NVDA", "Growth")] }, Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        body.GetProperty("code").GetString().Should().Be("invalid_classification");
        body.GetProperty("problems").EnumerateArray().Select(static p => p.GetString()).Should().HaveCount(2);
    }

    private static Microsoft.AspNetCore.Http.HttpContext ScopedContext()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IScopedAuthorizationService>(new SingleFundAuthorization(GrowthFund));
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Items[LoginSessionMiddleware.CurrentUserKey] = "pm@example.test";
        context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ViewTrades;
        return context;
    }

    private sealed class FixedBook(IReadOnlyList<AggregatedPosition> positions) : IAggregatePortfolioService
    {
        public IReadOnlyList<AggregatedPosition> GetAggregatedPositions(IReadOnlyList<string>? runIds = null) => positions;

        [Obsolete("Not used by the classification routes.")]
        public CrossStrategyExposureReport GetCrossStrategyExposure() => throw new NotSupportedException();

        [Obsolete("Not used by the classification routes.")]
        public NetSymbolPosition GetNetPositionForSymbol(string symbol) => throw new NotSupportedException();
    }

    private sealed class SingleFundAuthorization(Guid allowedAccountId) : IScopedAuthorizationService
    {
        public Task<ScopedAuthorizationDecisionDto> AuthorizeAsync(
            string actor,
            UserPermission requiredPermission,
            AccessScopeKindDto scopeKind,
            Guid? scopeId,
            UserPermission globalPermissions,
            CancellationToken ct = default)
        {
            var allowed = requiredPermission == UserPermission.ViewTrades
                && scopeKind == AccessScopeKindDto.Account
                && scopeId == allowedAccountId;
            return Task.FromResult(new ScopedAuthorizationDecisionDto(
                allowed, actor, requiredPermission, scopeKind, scopeId, allowed ? "Test grant." : "Test denial."));
        }
    }
}
