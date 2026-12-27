using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Tests.Strategies;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task RunMonitoring_OverHttp_ReadsARunningRun_AndPutsItInTheOperatorInbox()
    {
        var root = Directory.CreateTempSubdirectory("meridian-run-monitoring-");
        try
        {
            var store = new JsonlStrategyRunObservationStore(root.FullName);
            await using var app = await CreateAppAsync(services =>
            {
                RegisterRunReadServices(services);
                services.AddSingleton<IStrategyRunReviewStore>(new JsonlStrategyRunReviewStore(root.FullName));
                services.AddSingleton<IStrategyRunObservationStore>(store);
                services.AddSingleton(sp => new StrategyRunReviewService(
                    sp.GetRequiredService<IStrategyRepository>(), sp.GetRequiredService<IStrategyRunReviewStore>()));
                services.AddSingleton(sp => new StrategyRunMonitoringService(sp.GetRequiredService<IStrategyRepository>(), store));
                services.AddSingleton(sp => new StrategyRunReviewQueueService(
                    sp.GetRequiredService<IStrategyRepository>(), sp.GetRequiredService<IStrategyRunReviewStore>(),
                    sp.GetRequiredService<StrategyRunReviewService>(), monitoring: sp.GetRequiredService<StrategyRunMonitoringService>()));
            }, currentUserPermissions: UserPermission.ViewStrategies);
            var runs = app.Services.GetRequiredService<IStrategyRepository>();
            await runs.RecordRunAsync(StrategyRunResearchComparisonTests.Research() with { ParameterSet = null });
            await runs.RecordRunAsync(StrategyRunResearchComparisonTests.Paper() with { ParameterSet = null, EndedAt = null, Metrics = null });

            // Seen today, with a fall of 0.10 where the backtest's largest was 0.08.
            var now = DateTimeOffset.UtcNow;
            await store.AppendAsync(new StrategyRunObservationDto(
                "a1-1", "paper-1", "a1", now.AddMinutes(-2), ResumesRun: false, StrategyRunMonitoringTokens.ObservationDayClose, 1,
                DateOnly.FromDateTime(now.UtcDateTime), now.AddMinutes(-1), 1_000_000m, 900_000m, 900_000m, DescribesWholeAccount: false,
                100_000m, 0.10m, 1, 2, 100_000m, 100_000m, 0m, 2, 50, now.AddMinutes(-1), 2, 0, 0, 0));
            var client = app.GetTestClient();

            var response = await client.GetAsync("/api/workstation/runs/paper-1/monitoring");
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var reading = (await response.Content.ReadFromJsonAsync<StrategyRunMonitoringDto>(ServerJsonOptions))!;
            reading.Activity.Status.Should().Be(StrategyRunMonitoringTokens.ActivityUnknown, "this host has no engine");
            reading.Findings[0].Code.Should().Be("outside-research/max-drawdown");
            reading.Measures.Single(measure => measure.Code == "max-drawdown").Observed.Should().Be(0.10m);

            var inbox = await RunReviewInboxItemsAsync(client);
            inbox.Should().ContainSingle(item => item.RunId == "paper-1").Which.Label.Should().StartWith("Running strategy needs attention:");

            (await client.GetAsync("/api/workstation/runs/bt-1/monitoring")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync("/api/workstation/runs/absent/monitoring")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync($"/api/workstation/runs/paper-1/monitoring?asOf={Uri.EscapeDataString(now.AddDays(2).ToString("O"))}"))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RunMonitoring_NeedsStrategyAccess()
    {
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ExecuteTrades);

        (await app.GetTestClient().GetAsync("/api/workstation/runs/paper-1/monitoring")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
