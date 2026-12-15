using System.Net;
using System.Net.Http;
using System.Reflection;
using FluentAssertions;
using Meridian.Mcp.Services;
using Meridian.Mcp.Tools;
using ModelContextProtocol.Server;
using Xunit;

namespace Meridian.Tests.Mcp;

/// <summary>
/// The portfolio tools let an assistant answer "what do we hold, how exposed are we, is the desk
/// ready, and what does the cash ladder project?" They must only read allowlisted GET routes with
/// the operator's session, refuse values the server would silently clamp, and state a refusal or an
/// unconfigured service instead of relaying it as data.
/// </summary>
public sealed class PortfolioToolsTests
{
    private static readonly Guid Account = Guid.Parse("4c7e1b2a-9d3f-4e5a-8b6c-1d2e3f4a5b6c");

    [Fact]
    public async Task EveryTool_IssuesOneSessionGetToItsAllowlistedRoute()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var tools = CreateTools(handler);

        await tools.GetPortfolioPositionsAsync();
        await tools.GetPortfolioExposureAsync();
        await tools.GetSymbolExposureAsync(" BRK.B ");
        await tools.GetTradingReadinessAsync();
        await tools.GetTradingReadinessAsync(Account.ToString());
        await tools.GetCashLadderAsync();
        await tools.GetCashLadderAsync(fundAccountId: Account.ToString(), scenario: "rates-up-100bp", horizonDays: 366, bucketDays: 31, minimumCash: 250000.50m);
        await tools.GetCashLadderScenariosAsync();

        handler.Requests.Should().HaveCount(8);
        handler.Requests.Should().OnlyContain(request => request.Method == HttpMethod.Get);
        handler.Requests.Should().OnlyContain(request => request.Cookie.StartsWith("mdc-session=", StringComparison.Ordinal));
        handler.Requests.Should().OnlyContain(request => !request.HasAuthorization);
        handler.Requests.Select(request => request.Uri.PathAndQuery).Should().Equal(
            "/api/portfolio/aggregate",
            "/api/portfolio/exposure",
            "/api/portfolio/symbols/BRK.B/exposure",
            "/api/workstation/trading/readiness",
            $"/api/workstation/trading/readiness?fundAccountId={Account:D}",
            "/api/portfolio/cash-ladder?horizonDays=90&bucketDays=7",
            $"/api/portfolio/cash-ladder?horizonDays=366&bucketDays=31&scenario=rates-up-100bp&minimumCash=250000.50&fundAccountId={Account:D}",
            "/api/portfolio/cash-ladder/scenarios");
    }

    [Fact]
    public async Task Tools_RefuseValuesTheServerWouldClampOrMisroute_WithoutCallingIt()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        var tools = CreateTools(handler);

        // The ladder endpoint clamps horizon and bucket width silently, so an assistant would
        // describe a 366-day ladder as the 1000-day one it asked for.
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => tools.GetCashLadderAsync(horizonDays: 1000));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => tools.GetCashLadderAsync(horizonDays: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => tools.GetCashLadderAsync(bucketDays: 32));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetCashLadderAsync(fundAccountId: "acct-7"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetCashLadderAsync(scenario: "base\n"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetTradingReadinessAsync(Guid.Empty.ToString()));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetSymbolExposureAsync(" "));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetSymbolExposureAsync("AAPL\tMSFT"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetSymbolExposureAsync("AAPL\u2003MSFT"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetSymbolExposureAsync("../exposure"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetSymbolExposureAsync(new string('A', 65)));

        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task GetSymbolExposure_AcceptsPaddedOccOptionSymbol()
    {
        // OptionContractSpec.ToOccSymbol pads the root to six characters with spaces, and
        // portfolio positions return option symbols in that form, so an assistant must be able to
        // ask for the exposure of a symbol it just read.
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var tools = CreateTools(handler);

        await tools.GetSymbolExposureAsync("AAPL  260620C00210000");

        handler.Requests.Should().ContainSingle()
            .Which.Uri.AbsolutePath.Should().Be("/api/portfolio/symbols/AAPL%20%20260620C00210000/exposure");
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "Portfolio exposure access refused")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "has not configured the service")]
    [InlineData(HttpStatusCode.InternalServerError, "HTTP 500")]
    public async Task Failures_AreStatedWithoutRelayingTheResponseBody(HttpStatusCode status, string expected)
    {
        var tools = CreateTools(new RecordingHandler(status, "{\"grossExposure\":123456.78,\"detail\":\"sensitive\"}"));

        var result = await tools.GetPortfolioExposureAsync();

        result.Should().Contain(expected).And.NotContain("123456.78").And.NotContain("sensitive",
            "a refused or unavailable exposure read must never look like a figure");
    }

    [Fact]
    public async Task Unreachable_Api_IsReportedAsUnavailable()
    {
        var tools = CreateTools(new ThrowingHandler());

        (await tools.GetCashLadderAsync()).Should().Be("Cash ladder unavailable: cannot reach the configured workstation API.");
    }

    [Fact]
    public void PortfolioRoutes_AreAllowlistedReadsOnly()
    {
        var routes = new[]
        {
            PortfolioTools.AggregatePositionsRoute, PortfolioTools.ExposureRoute, PortfolioTools.SymbolExposureRoute,
            PortfolioTools.TradingReadinessRoute, PortfolioTools.CashLadderRoute, PortfolioTools.CashLadderScenariosRoute,
        };

        LedgerApiClient.OperationsReadRoutes.Should().Contain(routes);
        LedgerApiClient.OperationsReadRoutes.Should().NotContain(route =>
            route.Contains("brokerage-recovery", StringComparison.Ordinal) || route.Contains("watch-conditions", StringComparison.Ordinal)
            || route.Contains("/comparison", StringComparison.Ordinal) || route.EndsWith("/evaluate", StringComparison.Ordinal),
            "the portfolio tools add reads only; recovery syncs, watch-condition writes and evaluations stay in the workstation");
    }

    [Fact]
    public void PortfolioTools_ExposeTheDocumentedToolSet()
    {
        typeof(PortfolioTools).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .OfType<string>()
            .Should().BeEquivalentTo(
                "get_portfolio_positions", "get_portfolio_exposure", "get_symbol_exposure",
                "get_trading_readiness", "get_cash_ladder", "get_cash_ladder_scenarios");
    }

    private static PortfolioTools CreateTools(HttpMessageHandler handler) =>
        new(new LedgerApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8080/") },
            new("synthetic-operator", "synthetic-password")));

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, string Cookie, bool HasAuthorization);

    private sealed class RecordingHandler(HttpStatusCode status, string content = "[]") : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth/login")
            {
                var login = new HttpResponseMessage(HttpStatusCode.OK);
                login.Headers.Add("Set-Cookie", $"mdc-session={new string('A', 64)}; Path=/; HttpOnly");
                return Task.FromResult(login);
            }
            Requests.Add(new(request.Method, request.RequestUri, request.Headers.GetValues("Cookie").Single(), request.Headers.Authorization is not null));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(content) });
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("connection refused");
    }
}
