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
/// The capability tools let an assistant check what the routed execution gateway accepts and
/// whether it is connected, which providers serve an instrument type, and which workflows each
/// asset class is ready for, before proposing an action. Each one may only read its allowlisted
/// route with the operator's session and must state a refusal without implying support.
/// </summary>
public sealed class CapabilityToolsTests
{
    [Fact]
    public async Task EveryTool_IssuesOneSessionGetToItsAllowlistedRoute()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var tools = new CapabilityTools(CreateClient(handler));

        await tools.GetExecutionOrderTermsAsync();
        await tools.GetExecutionGatewayHealthAsync();
        await tools.GetProviderCapabilityMatrixAsync();
        await tools.GetInstrumentCapabilityAvailabilityAsync();
        await tools.GetInstrumentCapabilityAvailabilityAsync(" Bond ");
        await tools.GetBacktestSupportAsync();
        await tools.GetBacktestSupportAsync(" AAPL,ESZ6 ");
        await tools.GetMultiAssetCoverageAsync();
        await tools.GetMultiAssetCoverageAsync(fundAccountId: " {6F1D2A8E-3C4B-4B8E-9A51-0C2D7E3F9B10} ", entity: "Fund I LP", assetClass: "Bond");

        handler.Requests.Should().OnlyContain(request => request.Method == HttpMethod.Get);
        handler.Requests.Should().OnlyContain(request => request.Cookie.StartsWith("mdc-session=", StringComparison.Ordinal));
        handler.Requests.Select(request => request.Uri.PathAndQuery).Should().Equal(
            "/api/execution/order-terms",
            "/api/execution/health",
            "/api/providers/capability-matrix",
            "/api/providers/instrument-availability",
            "/api/providers/instrument-availability?instrumentType=Bond",
            "/api/workstation/strategy/backtest-support",
            "/api/workstation/strategy/backtest-support?symbols=AAPL%2CESZ6",
            "/api/workstation/portfolio/multi-asset-coverage",
            "/api/workstation/portfolio/multi-asset-coverage?fundAccountId=6f1d2a8e-3c4b-4b8e-9a51-0c2d7e3f9b10&entity=Fund%20I%20LP&assetClass=Bond");
    }

    [Fact]
    public void EveryToolRoute_IsInTheOperationsReadAllowlist()
    {
        LedgerApiClient.OperationsReadRoutes.Should().Contain([
            CapabilityTools.OrderTermsRoute,
            CapabilityTools.GatewayHealthRoute,
            CapabilityTools.ProviderCapabilityMatrixRoute,
            CapabilityTools.InstrumentAvailabilityRoute,
            CapabilityTools.BacktestSupportRoute,
            CapabilityTools.MultiAssetCoverageRoute]);
    }

    [Theory]
    [InlineData("FA-1")]
    [InlineData("acct-7")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Coverage_RefusesAFundAccountThatIsNotAGuid_WithoutCallingTheServer(string fundAccountId)
    {
        // The host answers 200 with no account evidence for an identifier it cannot parse, so the
        // answer would read as coverage scoped to an account that was never looked up.
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var tools = new CapabilityTools(CreateClient(handler));

        (await Assert.ThrowsAsync<ArgumentException>(() => tools.GetMultiAssetCoverageAsync(fundAccountId: fundAccountId)))
            .ParamName.Should().Be("fundAccountId");

        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Coverage_RefusesAFilterWithControlCharacters_WithoutCallingTheServer()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var tools = new CapabilityTools(CreateClient(handler));

        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetMultiAssetCoverageAsync(assetClass: "Bond\nEquity"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetMultiAssetCoverageAsync(entity: new string('e', 257)));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetInstrumentCapabilityAvailabilityAsync("Bond\r\nEquity"));

        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetBacktestSupportAsync(new string('A', 1025)));

        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "Provider capability matrix access refused")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Nothing can be inferred from its absence")]
    public async Task ProviderMatrix_AnUnreadableMatrixIsStated_NeverRelayedAsSupport(HttpStatusCode status, string expected)
    {
        var tools = new CapabilityTools(CreateClient(new RecordingHandler(status, "{\"supported\":true}")));

        var result = await tools.GetProviderCapabilityMatrixAsync();

        result.Should().Contain(expected).And.NotContain("supported", "a refused read must not relay any capability");
    }

    [Fact]
    public async Task GatewayHealth_WithNoGatewayConfigured_SaysNothingCanBeInferred()
    {
        var tools = new CapabilityTools(CreateClient(new RecordingHandler(HttpStatusCode.ServiceUnavailable, "No execution gateway is configured.")));

        var result = await tools.GetExecutionGatewayHealthAsync();

        result.Should().StartWith("Execution gateway health unavailable").And.Contain("Nothing can be inferred from its absence");
    }

    [Fact]
    public void CapabilityTools_ExposeTheDocumentedToolSet_AndEachSaysWhatItDoesNotEstablish()
    {
        var tools = typeof(CapabilityTools).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(method => (Name: method.GetCustomAttribute<McpServerToolAttribute>()?.Name,
                Description: method.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()?.Description))
            .Where(tool => tool.Name is not null)
            .ToArray();

        tools.Select(tool => tool.Name).Should().BeEquivalentTo(
            "get_execution_order_terms", "get_execution_gateway_health", "get_provider_capability_matrix",
            "get_instrument_capability_availability", "get_backtest_support", "get_multi_asset_coverage");
        tools.Should().OnlyContain(tool => tool.Description!.Contains("Reading it changes nothing", StringComparison.Ordinal));
        tools.Single(tool => tool.Name == "get_execution_order_terms").Description.Should().Contain("never authority to trade");
        tools.Single(tool => tool.Name == "get_provider_capability_matrix").Description.Should().Contain("implementation support only");
        tools.Single(tool => tool.Name == "get_instrument_capability_availability").Description.Should()
            .Contain("never market evidence").And.Contain("does not prove a symbol is entitled");
        tools.Single(tool => tool.Name == "get_backtest_support").Description.Should()
            .Contain("does not establish that price history is stored").And.Contain("never authority to trade");
    }

    private static LedgerApiClient CreateClient(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8080/") }, new("synthetic-operator", "synthetic-password"));

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, string Cookie);

    private sealed class RecordingHandler(HttpStatusCode status, string content) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/api/auth/login", StringComparison.Ordinal))
            {
                var login = new HttpResponseMessage(HttpStatusCode.OK);
                login.Headers.Add("Set-Cookie", $"mdc-session={new string('A', 64)}; Path=/; HttpOnly");
                return Task.FromResult(login);
            }

            Requests.Add(new RecordedRequest(request.Method, request.RequestUri,
                request.Headers.TryGetValues("Cookie", out var cookies) ? string.Join(';', cookies) : string.Empty));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(content) });
        }
    }
}
