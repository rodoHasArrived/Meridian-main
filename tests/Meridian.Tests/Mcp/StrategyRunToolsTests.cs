using System.Net;
using System.Net.Http;
using System.Reflection;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Mcp.Services;
using Meridian.Mcp.Tools;
using ModelContextProtocol.Server;
using Xunit;

namespace Meridian.Tests.Mcp;

/// <summary>
/// The strategy-run tools let an assistant follow a strategy from research into deployment. They must
/// only read allowlisted GET routes with the operator's session, refuse filters the server would
/// silently drop (an unknown mode returns every run), and state failures without relaying server detail.
/// </summary>
public sealed class StrategyRunToolsTests
{
    private static readonly Guid Account = Guid.Parse("6f1d2a8e-3c4b-4b8e-9a51-0c2d7e3f9b10");

    [Fact]
    public async Task EveryTool_IssuesOneSessionGetToItsAllowlistedRoute()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var tools = new StrategyRunTools(CreateClient(handler));

        await tools.ListStrategyRunsAsync(mode: "paper, LIVE,paper", status: "completed", strategyId: "mean reversion", limit: 20);
        await tools.CompareRunWithResearchAsync("paper:2026-12#1");
        await tools.CompareRunWithResearchAsync("paper-1", researchRunId: "bt-9");
        await tools.GetStrategyRevisionAssessmentAsync("paper-1", againstRunId: "bt-9");
        await tools.GetStrategyVersionDiffAsync("paper-1");
        await tools.GetStrategyRunAttributionAsync("paper-1");
        await tools.GetStrategyRunReviewPacketAsync("paper-1", fundAccountId: Account.ToString().ToUpperInvariant());
        await tools.GetStrategyRunReviewsAsync("paper-1", maxAgeDays: 30);
        await tools.GetStrategyRunReviewQueueAsync();
        await tools.GetStrategyRunReviewQueueAsync(maxAgeDays: 90, limit: 10);
        await tools.GetStrategyRunMonitoringAsync("paper-1");
        await tools.GetStrategyRunMonitoringAsync("paper-1", new DateTimeOffset(2026, 11, 6, 21, 0, 0, TimeSpan.Zero));
        await tools.GetStrategyRunDeploymentDraftsAsync("paper-1");
        await tools.GetStrategyDeploymentDraftAsync("dd-0123456789abcdef");

        handler.Requests.Should().HaveCount(14);
        handler.Requests.Should().OnlyContain(request => request.Method == HttpMethod.Get);
        handler.Requests.Should().OnlyContain(request => request.Cookie.StartsWith("mdc-session=", StringComparison.Ordinal));
        handler.Requests.Select(request => request.Uri.PathAndQuery).Should().Equal(
            "/api/workstation/runs/history?mode=Paper%2CLive&status=Completed&strategyId=mean%20reversion&limit=20",
            "/api/workstation/runs/paper%3A2026-12%231/research-comparison",
            "/api/workstation/runs/paper-1/research-comparison?researchRunId=bt-9",
            "/api/workstation/runs/paper-1/revision-assessment?againstRunId=bt-9",
            "/api/workstation/runs/paper-1/strategy-version-diff",
            "/api/workstation/runs/paper-1/attribution",
            $"/api/workstation/runs/paper-1/review-packet?fundAccountId={Account:D}",
            "/api/workstation/runs/paper-1/reviews?maxAgeDays=30",
            "/api/workstation/run-reviews/queue?limit=50",
            "/api/workstation/run-reviews/queue?maxAgeDays=90&limit=10",
            "/api/workstation/runs/paper-1/monitoring",
            "/api/workstation/runs/paper-1/monitoring?asOf=2026-11-06T21%3A00%3A00.0000000%2B00%3A00",
            "/api/workstation/runs/paper-1/deployment-drafts",
            "/api/workstation/deployment-drafts/dd-0123456789abcdef");
    }

    [Fact]
    public async Task Tools_RefuseFiltersTheServerWouldIgnore_WithoutCallingIt()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "[]");
        var tools = new StrategyRunTools(CreateClient(handler));

        // The history endpoint drops an unknown mode and answers with every run, which would let a
        // backtest be read as deployed evidence; it never reaches the API.
        (await Assert.ThrowsAsync<ArgumentException>(() => tools.ListStrategyRunsAsync(mode: "Paper,Simulated")))
            .Message.Should().Contain("Backtest, Paper, Live");
        await Assert.ThrowsAsync<ArgumentException>(() => tools.ListStrategyRunsAsync(status: "Done"));
        // Separators with no mode between them would otherwise send no filter at all.
        (await Assert.ThrowsAsync<ArgumentException>(() => tools.ListStrategyRunsAsync(mode: ",")))
            .Message.Should().Contain("Backtest");
        await Assert.ThrowsAsync<ArgumentException>(() => tools.ListStrategyRunsAsync(mode: " , "));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetStrategyRunDeploymentDraftsAsync(" .."));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetStrategyDeploymentDraftAsync(".. "));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => tools.ListStrategyRunsAsync(limit: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => tools.ListStrategyRunsAsync(limit: 501));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.CompareRunWithResearchAsync("../other"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.CompareRunWithResearchAsync(" "));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.CompareRunWithResearchAsync("paper-1", researchRunId: "bt/9"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetStrategyVersionDiffAsync("paper-1", againstRunId: "bt\n9"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetStrategyRunAttributionAsync("run\n1"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetStrategyRunReviewPacketAsync("paper-1", fundAccountId: "acct-7"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetStrategyRunReviewsAsync("../other"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => tools.GetStrategyRunReviewsAsync("paper-1", maxAgeDays: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => tools.GetStrategyRunReviewQueueAsync(maxAgeDays: 3651));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => tools.GetStrategyRunReviewQueueAsync(limit: 201));

        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public void ToolFilterVocabularies_MatchTheServerEnums()
    {
        StrategyRunTools.RunModes.Should().Equal(Enum.GetNames<StrategyRunMode>());
        StrategyRunTools.RunStatuses.Should().Equal(Enum.GetNames<StrategyRunStatus>());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "access refused")]
    [InlineData(HttpStatusCode.NotFound, "not evidence that the record does not exist")]
    [InlineData(HttpStatusCode.NotImplemented, "Nothing can be inferred from its absence")]
    [InlineData(HttpStatusCode.InternalServerError, "HTTP 500")]
    public async Task Failures_AreStatedWithoutRelayingTheResponseBody(HttpStatusCode status, string expected)
    {
        var tools = new StrategyRunTools(CreateClient(new RecordingHandler(status, "sensitive backend stack trace")));

        var result = await tools.CompareRunWithResearchAsync("paper-1");

        result.Should().StartWith("Research comparison").And.Contain(expected).And.NotContain("sensitive");
    }

    [Fact]
    public void StrategyRunRoutes_AreReadOnlyAndAllowlisted()
    {
        var routes = LedgerApiClient.OperationsReadRoutes.Where(route => route.StartsWith("api/workstation/run", StringComparison.Ordinal)).ToArray();

        routes.Should().BeEquivalentTo(
            "api/workstation/runs/history",
            "api/workstation/runs/{runId}/research-comparison",
            "api/workstation/runs/{runId}/revision-assessment",
            "api/workstation/runs/{runId}/strategy-version-diff",
            "api/workstation/runs/{runId}/review-packet",
            "api/workstation/runs/{runId}/attribution",
            // GET reads the retained reviews. Recording one is a POST, which this client cannot issue.
            "api/workstation/runs/{runId}/reviews",
            "api/workstation/runs/{runId}/monitoring",
            "api/workstation/run-reviews/queue",
            // GET reads the drafts that concern a run. Writing one is a POST, which this client cannot issue.
            "api/workstation/runs/{runId}/deployment-drafts");
        LedgerApiClient.OperationsReadRoutes.Should().Contain("api/workstation/deployment-drafts/{draftId}")
            .And.NotContain("api/workstation/deployment-drafts");
        routes.Should().NotContain(route => route.Contains("promot", StringComparison.OrdinalIgnoreCase)
            || route.Contains("stop", StringComparison.OrdinalIgnoreCase) || route.Contains("approve", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void StrategyRunTools_ExposeTheDocumentedToolSet()
    {
        var names = typeof(StrategyRunTools).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .OfType<string>()
            .ToArray();
        names.Should().BeEquivalentTo(
            "list_strategy_runs", "compare_run_with_research", "get_strategy_revision_assessment",
            "get_strategy_version_diff", "get_strategy_run_attribution", "get_strategy_run_review_packet",
            "get_strategy_run_reviews", "get_strategy_run_review_queue", "get_strategy_run_monitoring",
            "get_strategy_run_deployment_drafts", "get_strategy_deployment_draft");

        var root = FindRepoRoot();
        var readme = File.ReadAllText(Path.Combine(root, "src/Meridian.Mcp/README.md"));
        var table = readme[readme.IndexOf("#### Strategy-run tool routing", StringComparison.Ordinal)..];
        var context = File.ReadAllText(Path.Combine(root, ".claude/skills/_shared/project-context.md"));
        foreach (var name in names)
        {
            table.Split('\n').Count(line => line.StartsWith('|') && line.Contains($"| `{name}` |", StringComparison.Ordinal))
                .Should().Be(1, "the routing table should have exactly one row for {0}", name);
            context.Should().Contain($"`{name}`");
        }
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static LedgerApiClient CreateClient(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8080/") }, new("synthetic-operator", "synthetic-password"));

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
