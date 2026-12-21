using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Setup;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Mcp.Services;
using Meridian.Mcp.Tools;
using Meridian.Strategies.Models;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The MCP operations tools run against the real workstation endpoints with a real operator
/// session: what an assistant sees is exactly what that operator's permissions and company scope
/// allow, and every route the tools may read is a mapped GET endpoint.
/// </summary>
public sealed partial class WorkstationEndpointsTests
{
    private static readonly Guid McpSecurityId = Guid.Parse("2f6c1b8e-4d3a-4e2b-9c1d-7a8b9c0d1e2f");

    [Fact]
    public async Task McpOperationsTools_ReadThroughTheOperatorSession_WithinThatOperatorsCompanyOnly()
    {
        var loginCalls = new int[1];
        var breaks = new[]
        {
            McpBreak("brk-a-open", "company-a", ReconciliationBreakQueueStatus.Open, 1_250.50m),
            McpBreak("brk-a-resolved", "company-a", ReconciliationBreakQueueStatus.Resolved, 10m),
            McpBreak("brk-b-open", "company-b", ReconciliationBreakQueueStatus.Open, 99m),
        };
        await using var app = await CreateMcpAuthenticationHostAsync(Guid.NewGuid(), Guid.NewGuid(), loginCalls,
            configureServices: services =>
            {
                services.AddSingleton(McpBreakQueue(breaks));
                services.AddSingleton(McpSecurityMaster());
            },
            mapEndpoints: app => app.MapExecutionEndpoints(ServerJsonOptions));
        using var aliceHttp = app.GetTestClient();
        aliceHttp.BaseAddress = new Uri("https://localhost/");
        var alice = new OperationsTools(new LedgerApiClient(aliceHttp, new("alice", McpFixturePassword)));

        using (var open = JsonDocument.Parse(await alice.ListReconciliationBreaksAsync(status: "open")))
        {
            var rows = open.RootElement.EnumerateArray().ToArray();
            rows.Select(row => row.GetProperty("breakId").GetString()).Should().Equal("brk-a-open");
            rows[0].GetProperty("variance").GetDecimal().Should().Be(1_250.50m, "the server-reported variance is relayed unchanged");
        }

        using (var all = JsonDocument.Parse(await alice.ListReconciliationBreaksAsync()))
            all.RootElement.EnumerateArray().Select(row => row.GetProperty("breakId").GetString())
                .Should().BeEquivalentTo("brk-a-open", "brk-a-resolved");

        using (var detail = JsonDocument.Parse(await alice.GetReconciliationBreakAsync("brk-a-open")))
            detail.RootElement.GetProperty("breakId").GetString().Should().Be("brk-a-open");

        (await alice.GetReconciliationBreakAsync("brk-b-open")).Should()
            .Be("Reconciliation break not found or not visible to this operator. This is not evidence that the record does not exist.",
                "another company's break must look exactly like an unknown one");

        using (var securities = JsonDocument.Parse(await alice.SearchSecurityMasterAsync("ACME")))
        {
            var security = securities.RootElement.EnumerateArray().Single();
            security.GetProperty("securityId").GetGuid().Should().Be(McpSecurityId);
            security.GetProperty("economicDefinition").GetProperty("currency").GetString().Should().Be("USD");
            security.GetProperty("economicDefinition").GetProperty("version").GetInt64().Should().Be(3);
        }

        using (var audit = JsonDocument.Parse(await alice.SearchAuditTrailAsync(searchText: "anything")))
        {
            audit.RootElement.GetProperty("totalMatched").GetInt32().Should().Be(0);
            audit.RootElement.GetProperty("coverageNote").GetString().Should().Contain("Retained evidence only");
            audit.RootElement.GetProperty("sources").EnumerateArray()
                .Should().Contain(source => source.GetProperty("state").GetString() == "Unavailable",
                    "an empty timeline must say which sources were not available rather than imply nothing happened");
        }

        using var bobHttp = app.GetTestClient();
        bobHttp.BaseAddress = aliceHttp.BaseAddress;
        var bob = new OperationsTools(new LedgerApiClient(bobHttp, new("bob", McpFixturePassword)));
        using (var bobBreaks = JsonDocument.Parse(await bob.ListReconciliationBreaksAsync()))
            bobBreaks.RootElement.EnumerateArray().Select(row => row.GetProperty("breakId").GetString())
                .Should().Equal("brk-b-open");

        loginCalls[0].Should().Be(2, "each operator signs in once and a refusal never triggers another identity");
    }

    [Fact]
    public async Task McpListReconciliationBreaks_TeamAssigneeAndCounterpartyFilters_NarrowTheServerResult()
    {
        // The tool advertises these three filters. The endpoint used to bind only status, fund account
        // and ledger book, so "breaks assigned to ops lead" returned every break in scope.
        var breaks = new[]
        {
            McpBreak("brk-lead-treasury", "company-a", ReconciliationBreakQueueStatus.Open, 100m)
                with { AssignedTo = "ops lead", Team = "Treasury", Counterparty = "Prime Broker One" },
            McpBreak("brk-analyst-treasury", "company-a", ReconciliationBreakQueueStatus.Open, 200m)
                with { AssignedTo = "analyst", Team = "Treasury", Counterparty = "Custodian Two" },
            McpBreak("brk-unassigned", "company-a", ReconciliationBreakQueueStatus.Open, 300m),
            McpBreak("brk-other-company", "company-b", ReconciliationBreakQueueStatus.Open, 400m)
                with { AssignedTo = "ops lead", Team = "Treasury", Counterparty = "Prime Broker One" },
        };
        await using var app = await CreateMcpAuthenticationHostAsync(Guid.NewGuid(), Guid.NewGuid(), new int[1],
            configureServices: services => services.AddSingleton(McpBreakQueue(breaks)),
            mapEndpoints: app => app.MapExecutionEndpoints(ServerJsonOptions));
        using var http = app.GetTestClient();
        http.BaseAddress = new Uri("https://localhost/");
        var alice = new OperationsTools(new LedgerApiClient(http, new("alice", McpFixturePassword)));

        async Task<string?[]> IdsAsync(string? team = null, string? assignee = null, string? counterparty = null)
        {
            using var document = JsonDocument.Parse(await alice.ListReconciliationBreaksAsync(
                team: team, assignee: assignee, counterparty: counterparty));
            return document.RootElement.EnumerateArray().Select(row => row.GetProperty("breakId").GetString()).ToArray();
        }

        (await IdsAsync(assignee: "OPS LEAD")).Should().Equal(["brk-lead-treasury"],
            "the assignee filter is case-insensitive and never reaches into another company");
        (await IdsAsync(team: "treasury")).Should().BeEquivalentTo("brk-lead-treasury", "brk-analyst-treasury");
        (await IdsAsync(counterparty: "Custodian Two")).Should().Equal("brk-analyst-treasury");
        (await IdsAsync(team: "Treasury", assignee: "analyst", counterparty: "Prime Broker One")).Should().BeEmpty(
            "filters combine with AND");
        (await IdsAsync(assignee: "nobody")).Should().BeEmpty("an unmatched filter is an empty result, not the whole queue");
        (await IdsAsync()).Should().BeEquivalentTo("brk-lead-treasury", "brk-analyst-treasury", "brk-unassigned");
    }

    [Fact]
    public async Task McpSetupReadiness_ReadsTheHostEvaluatedPlanThroughTheOperatorSession_WithoutWritingProgress()
    {
        using var artifacts = Meridian.Testing.TestArtifactDirectory.Create(nameof(McpSetupReadiness_ReadsTheHostEvaluatedPlanThroughTheOperatorSession_WithoutWritingProgress));
        var configPath = Path.Combine(artifacts.RootPath, "appsettings.json");
        var configStore = new Meridian.Application.UI.ConfigStore(configPath);
        await configStore.SaveAsync(new Meridian.Core.Config.AppConfig(DataRoot: artifacts.RootPath, DataSource: Meridian.Core.Config.DataSourceKind.Synthetic));
        await using var app = await CreateMcpAuthenticationHostAsync(Guid.NewGuid(), Guid.NewGuid(), new int[1],
            configureServices: services => services.AddSingleton(sp => new SetupAssistantService(configStore, sp)),
            mapEndpoints: app => app.MapSetupAssistantEndpoints());
        using var http = app.GetTestClient();
        http.BaseAddress = new Uri("https://localhost/");
        var tools = new OperationsTools(new LedgerApiClient(http, new("alice", McpFixturePassword)));

        using var plan = JsonDocument.Parse(await tools.GetSetupReadinessAsync());

        plan.RootElement.GetProperty("evaluatedBy").GetString().Should().Be("host");
        var capabilities = plan.RootElement.GetProperty("capabilities").EnumerateArray()
            .ToDictionary(item => item.GetProperty("id").GetString()!, item => item.GetProperty("status").GetString());
        capabilities["live-execution"].Should().Be("RestrictedByAuthorization", "setup never establishes trading authority");
        capabilities["investment-accounting"].Should().NotBe("Ready", "no ledger database is configured in this host");
        Directory.Exists(Path.Combine(artifacts.RootPath, "workspaces")).Should().BeFalse("reading the plan never writes personal progress");
    }

    [Fact]
    public async Task McpOperationsTools_EveryAllowlistedRouteIsAMappedGetEndpoint()
    {
        using var artifacts = Meridian.Testing.TestArtifactDirectory.Create(nameof(McpOperationsTools_EveryAllowlistedRouteIsAMappedGetEndpoint));
        var configPath = Path.Combine(artifacts.RootPath, "appsettings.json");
        await using var app = await CreateMcpAuthenticationHostAsync(Guid.NewGuid(), Guid.NewGuid(), new int[1],
            configureServices: services =>
            {
                services.AddSingleton(new Meridian.Application.UI.ConfigStore(configPath));
                services.AddSingleton(new Meridian.Ui.Shared.Services.ConfigStore(configPath));
                services.AddSingleton<Meridian.Ui.Shared.Services.ProviderReadinessService>();
                services.AddSingleton<SetupAssistantService>();
            },
            mapEndpoints: app =>
            {
                app.MapExecutionEndpoints(ServerJsonOptions);
                app.MapFundAccountEndpoints(ServerJsonOptions);
                app.MapSetupAssistantEndpoints();
                app.MapProviderModuleEndpoints(ServerJsonOptions);
                app.MapProviderEndpoints(ServerJsonOptions);
                app.MapPortfolioCashLadderEndpoints(ServerJsonOptions);
            });
        var getRoutes = app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true)
            .Select(endpoint => NormalizeRoute(endpoint.RoutePattern.RawText!).TrimEnd('/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        LedgerApiClient.OperationsReadRoutes.Select(route => "/" + route)
            .Should().OnlyContain(route => getRoutes.Contains(route), "an operations tool must only read a route the workstation serves as GET");
    }

    [Fact]
    public async Task McpStrategyRunTools_FollowAPaperRunToItsResearch_WithinTheOperatorsCompanyOnly()
    {
        var loginCalls = new int[1];
        await using var app = await CreateMcpAuthenticationHostAsync(Guid.NewGuid(), Guid.NewGuid(), loginCalls);
        var repository = app.Services.GetRequiredService<IStrategyRepository>();
        var paper = BuildReconciliationReadyRun("mcp-paper-a") with
        {
            RunType = RunType.Paper,
            ParentRunId = "mcp-company-a",
            ParameterSet = new Dictionary<string, string> { ["workstationTenantId"] = "company-a", ["workstationCompanyId"] = "company-a" },
        };
        await repository.RecordRunAsync(paper);

        using var aliceHttp = app.GetTestClient();
        aliceHttp.BaseAddress = new Uri("https://localhost/");
        var alice = new StrategyRunTools(new LedgerApiClient(aliceHttp, new("alice", McpFixturePassword)));

        using (var all = JsonDocument.Parse(await alice.ListStrategyRunsAsync()))
            all.RootElement.EnumerateArray().Select(run => run.GetProperty("runId").GetString())
                .Should().BeEquivalentTo(["mcp-company-a", "mcp-paper-a"], "another company's run must not be listed");

        using (var deployed = JsonDocument.Parse(await alice.ListStrategyRunsAsync(mode: "paper, live")))
            deployed.RootElement.EnumerateArray().Select(run => run.GetProperty("runId").GetString())
                .Should().Equal(["mcp-paper-a"], "the mode filter must reach the server instead of being dropped");

        using (var comparison = JsonDocument.Parse(await alice.CompareRunWithResearchAsync("mcp-paper-a")))
        {
            comparison.RootElement.GetProperty("researchRunId").GetString()
                .Should().Be("mcp-company-a", "the nearest backtest among the run's parents is its research");
            comparison.RootElement.GetProperty("status").GetString().Should().Be(StrategyRunResearchComparisonTokens.StatusCompared);
            comparison.RootElement.GetProperty("method").GetString().Should().Contain("not a statistical test");
            comparison.RootElement.GetProperty("measures").GetArrayLength().Should().BeGreaterThan(0);
        }

        using (var backtest = JsonDocument.Parse(await alice.CompareRunWithResearchAsync("mcp-company-a")))
            backtest.RootElement.GetProperty("status").GetString().Should().Be(StrategyRunResearchComparisonTokens.StatusNotDeployed);

        using (var attribution = JsonDocument.Parse(await alice.GetStrategyRunAttributionAsync("mcp-paper-a")))
            attribution.RootElement.GetProperty("runId").GetString().Should().Be("mcp-paper-a");

        using var bobHttp = app.GetTestClient();
        bobHttp.BaseAddress = aliceHttp.BaseAddress;
        var bob = new StrategyRunTools(new LedgerApiClient(bobHttp, new("bob", McpFixturePassword)));
        (await bob.CompareRunWithResearchAsync("mcp-paper-a")).Should()
            .Be("Research comparison not found or not visible to this operator. This is not evidence that the record does not exist.",
                "another company's run must read exactly like an unknown one");
        (await bob.GetStrategyRunAttributionAsync("mcp-paper-a")).Should().Contain("not found or not visible");
        using (var bobRuns = JsonDocument.Parse(await bob.ListStrategyRunsAsync()))
            bobRuns.RootElement.EnumerateArray().Select(run => run.GetProperty("runId").GetString())
                .Should().Equal(["mcp-company-b"]);

        loginCalls[0].Should().Be(2);
    }

    private static string NormalizeRoute(string pattern) =>
        "/" + System.Text.RegularExpressions.Regex.Replace(pattern.TrimStart('/'), @"\{([^:}]+)(:[^}]*)?\}", "{$1}");

    private static ReconciliationBreakQueueItem McpBreak(string breakId, string company, ReconciliationBreakQueueStatus status, decimal variance) =>
        new(breakId, "run-" + company, "Synthetic strategy", ReconciliationBreakCategory.AmountMismatch, status, variance,
            "Synthetic cash difference", null, DateTimeOffset.Parse("2026-12-01T10:00:00Z"), DateTimeOffset.Parse("2026-12-01T10:00:00Z"))
        { TenantId = company, CompanyId = company };

    private static IReconciliationBreakQueueRepository McpBreakQueue(IReadOnlyList<ReconciliationBreakQueueItem> items)
    {
        var repository = Substitute.For<IReconciliationBreakQueueRepository>();
        repository.GetAllAsync(Arg.Any<ReconciliationBreakQueueScope>(), Arg.Any<ReconciliationBreakQueueStatus?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var scope = call.ArgAt<ReconciliationBreakQueueScope>(0);
                var status = call.ArgAt<ReconciliationBreakQueueStatus?>(1);
                return (IReadOnlyList<ReconciliationBreakQueueItem>)items.Where(scope.Owns)
                    .Where(item => status is null || item.Status == status).ToArray();
            });
        repository.GetByIdAsync(Arg.Any<ReconciliationBreakQueueScope>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var scope = call.ArgAt<ReconciliationBreakQueueScope>(0);
                return items.FirstOrDefault(item => item.BreakId == call.ArgAt<string>(1) && scope.Owns(item));
            });
        return repository;
    }

    private static ISecurityMasterQueryService McpSecurityMaster()
    {
        var securities = Substitute.For<ISecurityMasterQueryService>();
        securities.SearchAsync(Arg.Any<SecuritySearchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new[] { new SecuritySummaryDto(McpSecurityId, "Equity", SecurityStatusDto.Active, "Acme Corp", "ACME", "USD", 3) });
        return securities;
    }
}
