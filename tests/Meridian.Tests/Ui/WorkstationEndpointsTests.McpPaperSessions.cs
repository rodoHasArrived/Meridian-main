using System.Text.Json;
using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Mcp.Services;
using Meridian.Mcp.Tools;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ExecutionServices = Meridian.Execution.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// The MCP paper-session tools read the server-computed transaction cost analysis through a real
/// operator session against the real execution endpoints and a durable paper-session store. Commission
/// coverage is relayed as the server computed it, so a fill without a commission amount is never
/// presented as a free fill.
/// </summary>
public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task McpPaperSessionTools_ListSessionsAndRelayServerComputedTca_ThroughTheOperatorSession()
    {
        using var artifacts = Meridian.Testing.TestArtifactDirectory.Create(nameof(McpPaperSessionTools_ListSessionsAndRelayServerComputedTca_ThroughTheOperatorSession));
        await using var app = await CreateMcpAuthenticationHostAsync(Guid.NewGuid(), Guid.NewGuid(), new int[1],
            configureServices: services =>
            {
                services.AddSingleton(_ => new ExecutionServices.ExecutionAuditTrailService(
                    new ExecutionServices.ExecutionAuditTrailOptions(Path.Combine(artifacts.RootPath, "audit")),
                    NullLogger<ExecutionServices.ExecutionAuditTrailService>.Instance));
                services.AddSingleton<ExecutionServices.IPaperSessionStore>(_ => new ExecutionServices.JsonlFilePaperSessionStore(
                    Path.Combine(artifacts.RootPath, "sessions"),
                    NullLogger<ExecutionServices.JsonlFilePaperSessionStore>.Instance));
                services.AddSingleton(sp => new ExecutionServices.PaperSessionPersistenceService(
                    NullLogger<ExecutionServices.PaperSessionPersistenceService>.Instance,
                    sp.GetRequiredService<ExecutionServices.IPaperSessionStore>(),
                    sp.GetRequiredService<ExecutionServices.ExecutionAuditTrailService>()));
            },
            mapEndpoints: app => app.MapExecutionEndpoints(ServerJsonOptions));
        var persistence = app.Services.GetRequiredService<ExecutionServices.PaperSessionPersistenceService>();
        await persistence.InitialiseAsync();
        var session = await persistence.CreateSessionAsync(new("mcp-cost-study", "Synthetic TCA", 50_000m, ["ACME", "BETA"]));
        // ACME: 100 x 50.00 = 5,000 notional with a 2.50 commission (5 bps). BETA: 10 x 100.00 = 1,000
        // notional with no commission amount, which must reduce coverage rather than read as free.
        await persistence.RecordFillAsync(session.SessionId, SyntheticFill("ACME", 100m, 50m, 2.50m));
        await persistence.RecordFillAsync(session.SessionId, SyntheticFill("BETA", 10m, 100m, null));

        using var http = app.GetTestClient();
        http.BaseAddress = new Uri("https://localhost/");
        var tools = new PaperSessionTools(new LedgerApiClient(http, new("alice", McpFixturePassword)));

        using (var sessions = JsonDocument.Parse(await tools.ListPaperSessionsAsync()))
            sessions.RootElement.EnumerateArray().Select(row => row.GetProperty("sessionId").GetString())
                .Should().Contain(session.SessionId);

        using (var tca = JsonDocument.Parse(await tools.GetPaperSessionTcaAsync(session.SessionId)))
        {
            tca.RootElement.GetProperty("sessionId").GetString().Should().Be(session.SessionId);
            var costs = tca.RootElement.GetProperty("costSummary");
            costs.GetProperty("totalFills").GetInt32().Should().Be(2);
            costs.GetProperty("totalCommissions").GetDecimal().Should().Be(2.50m);
            costs.GetProperty("totalNotional").GetDecimal().Should().Be(6_000m);
            var coverage = costs.GetProperty("commissionCoverage");
            coverage.GetProperty("reportedFills").GetInt32().Should().Be(1, "the BETA fill carried no commission amount");
            coverage.GetProperty("reportedRateBps").GetDecimal().Should().Be(5m, "the covered rate excludes the uncovered notional");
            tca.RootElement.GetProperty("symbolSummaries").EnumerateArray()
                .Single(row => row.GetProperty("symbol").GetString() == "BETA")
                .GetProperty("commissionCoverage").GetProperty("reportedRateBps").ValueKind
                .Should().Be(JsonValueKind.Null, "no commission evidence is not a zero-cost fill");
        }

        (await tools.GetPaperSessionTcaAsync("unknown-session")).Should()
            .Be("Paper session transaction cost analysis not found or not visible to this operator. This is not evidence that the record does not exist.");
    }

    private static ExecutionReport SyntheticFill(string symbol, decimal quantity, decimal price, decimal? commission) => new()
    {
        OrderId = $"mcp-fill-{symbol}",
        ReportType = ExecutionReportType.Fill,
        Symbol = symbol,
        Side = OrderSide.Buy,
        OrderStatus = OrderStatus.Filled,
        OrderQuantity = quantity,
        FilledQuantity = quantity,
        FillPrice = price,
        Commission = commission,
        Timestamp = new DateTimeOffset(2026, 12, 15, 15, 30, 0, TimeSpan.Zero)
    };
}
