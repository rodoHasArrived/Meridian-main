using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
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
/// The watch-condition routes end to end over a test host: a saved condition is evaluated against the
/// same exposure the portfolio exposure route reports, preview saves nothing, and authority and
/// conflicts surface as stable status codes.
/// </summary>
public sealed class PortfolioWatchConditionEndpointsTests : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("meridian-watch-endpoints-");
    private readonly FakeAggregator _aggregator = new();
    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        _root.Delete(recursive: true);
    }

    private async Task<HttpClient> StartAsync(bool withAggregator = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new PortfolioWatchConditionStore(_root.FullName));
        if (withAggregator)
            builder.Services.AddSingleton<IAggregatePortfolioService>(_aggregator);
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            // AdminMaintenance reads the whole aggregation, so the test exposure is exactly what the
            // fake reports; fund-scope filtering itself is covered by WorkstationPortfolioAggregationScopeTests.
            var permissions = UserPermission.ViewTrades | UserPermission.AdminMaintenance;
            if (context.Request.Headers.ContainsKey("Can-Modify-Config"))
                permissions |= UserPermission.ModifyConfig;
            if (context.Request.Headers.ContainsKey("No-Trade-Read"))
                permissions = UserPermission.None;
            context.Items[LoginSessionMiddleware.CurrentUserKey] =
                context.Request.Headers.TryGetValue("As-User", out var user) ? user.ToString() : "analyst@example.test";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            await next();
        });
        _app.MapPortfolioWatchConditionEndpoints(Json);
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private static PortfolioWatchConditionDefinitionDto GrossAbove(decimal threshold) =>
        new("Gross above budget", PortfolioWatchMetrics.GrossExposure, PortfolioWatchComparators.Above, threshold);

    private static string Route(string template, string conditionId) => template.Replace("{conditionId}", conditionId);

    [Fact]
    public async Task ACompleteWorkflow_SaveEvaluateReviseAndReevaluate_UsesTheAuthorizedExposure()
    {
        var client = await StartAsync();
        _aggregator.Hold("AAPL", quantity: 100m, cost: 150m);   // 15,000
        _aggregator.Hold("MSFT", quantity: -20m, cost: 250m);   //  5,000 short; gross 20,000

        var created = await client.PostAsJsonAsync(UiApiRoutes.PortfolioWatchConditions,
            new CreatePortfolioWatchConditionRequest("personal", GrossAbove(18_000m), "Gross budget"), Json);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var condition = (await created.Content.ReadFromJsonAsync<PortfolioWatchConditionDto>(Json))!;

        var firstRun = await EvaluateAsync(client);
        var revised = await client.PutAsJsonAsync(Route(UiApiRoutes.PortfolioWatchConditionById, condition.ConditionId),
            new RevisePortfolioWatchConditionRequest(1, GrossAbove(25_000m), "Budget raised"), Json);
        var secondRun = await EvaluateAsync(client);
        var catalog = await client.GetFromJsonAsync<PortfolioWatchConditionCatalogDto>(UiApiRoutes.PortfolioWatchConditions, Json);

        firstRun.Results.Should().ContainSingle().Which.Should().Match<PortfolioWatchEvaluationDto>(result =>
            result.State == PortfolioWatchStates.Flagged && result.ObservedValue == 20_000m && result.Revision == 1);
        firstRun.Limitations.Should().Contain(limitation => limitation.Contains("does not block, size or submit orders"));
        revised.StatusCode.Should().Be(HttpStatusCode.OK);
        secondRun.Results.Should().ContainSingle().Which.Should().Match<PortfolioWatchEvaluationDto>(result =>
            result.State == PortfolioWatchStates.Clear && result.Revision == 2 && result.Changed && result.PreviousState == PortfolioWatchStates.Flagged);
        catalog!.Conditions.Single().LastEvaluation!.State.Should().Be(PortfolioWatchStates.Clear);
        catalog.Metrics.Should().Contain(metric => metric.Metric == PortfolioWatchMetrics.SymbolShareOfGross && metric.Unit == PortfolioWatchUnits.Percent);
        catalog.Authority.Should().Contain("do not change governed risk limits");
    }

    [Fact]
    public async Task Preview_MeasuresADraft_WithoutSavingOrRetainingAnything()
    {
        var client = await StartAsync();
        _aggregator.Hold("AAPL", quantity: 100m, cost: 150m);

        var preview = await client.PostAsJsonAsync(UiApiRoutes.PortfolioWatchConditionPreview,
            new PreviewPortfolioWatchConditionRequest(
                new PortfolioWatchConditionDefinitionDto("Largest holding", PortfolioWatchMetrics.SymbolShareOfGross, PortfolioWatchComparators.Above, 50m)), Json);
        var body = (await preview.Content.ReadFromJsonAsync<PortfolioWatchConditionPreviewDto>(Json))!;
        var catalog = await client.GetFromJsonAsync<PortfolioWatchConditionCatalogDto>(UiApiRoutes.PortfolioWatchConditions, Json);

        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        body.State.Should().Be(PortfolioWatchStates.Flagged);
        body.ObservedValue.Should().Be(100m);
        body.Explanation.Should().Contain("Largest holding (AAPL)");
        catalog!.Conditions.Should().BeEmpty();
        File.Exists(Path.Combine(_root.FullName, "portfolio-watch", "conditions.json")).Should().BeFalse();
    }

    [Fact]
    public async Task RefusalsCarryStableCodes()
    {
        var client = await StartAsync();

        var badUnit = await client.PostAsJsonAsync(UiApiRoutes.PortfolioWatchConditions,
            new CreatePortfolioWatchConditionRequest("personal",
                new PortfolioWatchConditionDefinitionDto("Share", PortfolioWatchMetrics.SymbolShareOfGross, PortfolioWatchComparators.Above, 150m), "Bounds"), Json);
        var orderAction = await client.PostAsJsonAsync(UiApiRoutes.PortfolioWatchConditions,
            new CreatePortfolioWatchConditionRequest("personal", GrossAbove(1m) with { Action = "submit-order" }, "Act"), Json);
        var sharedWithoutAuthority = await client.PostAsJsonAsync(UiApiRoutes.PortfolioWatchConditions,
            new CreatePortfolioWatchConditionRequest("shared", GrossAbove(1m), "Desk-wide"), Json);
        var created = await client.PostAsJsonAsync(UiApiRoutes.PortfolioWatchConditions,
            new CreatePortfolioWatchConditionRequest("personal", GrossAbove(1m), "Start"), Json);
        var id = (await created.Content.ReadFromJsonAsync<PortfolioWatchConditionDto>(Json))!.ConditionId;
        await client.PutAsJsonAsync(Route(UiApiRoutes.PortfolioWatchConditionById, id), new RevisePortfolioWatchConditionRequest(1, GrossAbove(2m), "One"), Json);
        var stale = await client.PutAsJsonAsync(Route(UiApiRoutes.PortfolioWatchConditionById, id), new RevisePortfolioWatchConditionRequest(1, GrossAbove(3m), "Two"), Json);
        using var otherUser = new HttpRequestMessage(HttpMethod.Put, Route(UiApiRoutes.PortfolioWatchConditionById, id))
        {
            Content = JsonContent.Create(new RevisePortfolioWatchConditionRequest(2, GrossAbove(3m), "Not mine"), options: Json)
        };
        otherUser.Headers.Add("As-User", "someone-else@example.test");
        var hidden = await client.SendAsync(otherUser);

        badUnit.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await badUnit.Content.ReadAsStringAsync()).Should().Contain("between 0 and 100");
        orderAction.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await orderAction.Content.ReadAsStringAsync()).Should().Contain("action_not_permitted");
        sharedWithoutAuthority.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        hidden.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task CallersWithoutTradeRead_AreRefused_AndAMissingAggregatorIsExplicit()
    {
        var client = await StartAsync(withAggregator: false);

        using var noRead = new HttpRequestMessage(HttpMethod.Get, UiApiRoutes.PortfolioWatchConditions);
        noRead.Headers.Add("No-Trade-Read", "1");
        var refused = await client.SendAsync(noRead);
        var evaluate = await client.PostAsync(UiApiRoutes.PortfolioWatchConditionEvaluate, content: null);

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        evaluate.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    private static async Task<PortfolioWatchEvaluationRunDto> EvaluateAsync(HttpClient client)
    {
        var response = await client.PostAsync(UiApiRoutes.PortfolioWatchConditionEvaluate, content: null);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<PortfolioWatchEvaluationRunDto>(Json))!;
    }

    private sealed class FakeAggregator : IAggregatePortfolioService
    {
        private readonly List<AggregatedPosition> _positions = [];

        public void Hold(string symbol, decimal quantity, decimal cost) =>
            _positions.Add(new AggregatedPosition(symbol, quantity, Math.Max(quantity, 0m), Math.Max(-quantity, 0m), cost, 0m,
                [new RunPositionContribution("run-1", "paper", quantity, cost, 0m)]));

        public IReadOnlyList<AggregatedPosition> GetAggregatedPositions(IReadOnlyList<string>? runIds = null) => _positions;

        [Obsolete("Not used by watch conditions.")]
        public CrossStrategyExposureReport GetCrossStrategyExposure() => throw new NotSupportedException();

        [Obsolete("Not used by watch conditions.")]
        public NetSymbolPosition GetNetPositionForSymbol(string symbol) => throw new NotSupportedException();
    }
}
