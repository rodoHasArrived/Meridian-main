using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Adapters;
using Meridian.Execution.Live;
using Meridian.Execution.Services;
using Meridian.Strategies.Live;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// The undeliverable-report reason distinguishes a run whose bounded inbox was full from a run
/// whose report admission was already closed when the report arrived.
/// </summary>
public sealed partial class LiveTradingEngineTests
{
    [Fact]
    public async Task UndeliverableReports_ReasonDistinguishesCapacityFromClosedAdmission()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), $"engine-undeliverable-reason-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataRoot);
        var repository = new InMemoryRunRepository();
        var hub = new LiveMarketEventHub();
        var cache = new LiveMarketDataCache();
        var gateway = new ControllableExecutionGateway();
        var strategy = new BlockingFillLiveStrategy("undeliverable-reason-strategy", orderCount: 4);
        var catalog = new LiveStrategyCatalog().Register(strategy.StrategyId, _ => strategy);
        try
        {
            await using var auditTrail = new ExecutionAuditTrailService(
                new ExecutionAuditTrailOptions(Path.Combine(dataRoot, "audit")),
                NullLogger<ExecutionAuditTrailService>.Instance);
            await using var oms = new OrderManagementSystem(
                gateway,
                NullLogger<OrderManagementSystem>.Instance);
            await oms.StartAsync();
            await using var engine = CreateEngine(
                repository,
                hub,
                cache,
                oms,
                catalog,
                new LiveTradingEngineOptions { FillReportQueueCapacity = 1 },
                auditTrail: auditTrail);
            var run = CreatePaperRun(
                strategy.StrategyId,
                new Dictionary<string, string> { ["symbols"] = "AAPL" });
            await repository.RecordRunAsync(run);

            (await engine.TryLaunchAsync(run)).Launched.Should().BeTrue();
            await PublishTradesUntilAsync(hub, cache, "AAPL", 100m, () => gateway.Requests.Count == 4);
            var requests = gateway.Requests.ToArray();

            try
            {
                // Fill 1 holds the run's fill handler; fill 2 occupies the single inbox slot.
                await gateway.PublishAsync(BuildFill(requests[0]));
                await strategy.FillHandlerEntered.Task.WaitAsync(WaitBudget);
                await gateway.PublishAsync(BuildFill(requests[1]));
                // Fill 3 finds the inbox full; accounting it closes the run's report admission.
                await gateway.PublishAsync(BuildFill(requests[2]));
                // Fill 4 arrives while the run is still active but no longer admits reports.
                await gateway.PublishAsync(BuildFill(requests[3]));

                var failures = await WaitForFillDeliveryFailuresAsync(auditTrail, run.RunId, expected: 2);

                failures.Should().ContainSingle(entry => entry.OrderId == requests[2].ClientOrderId)
                    .Which.Message.Should().EndWith($"Run '{run.RunId}' reached its bounded delivery capacity.");
                failures.Should().ContainSingle(entry => entry.OrderId == requests[3].ClientOrderId)
                    .Which.Message.Should().EndWith(
                        $"Run '{run.RunId}' closed report admission before the report reached its session.");
                (await repository.FailedRun.Task.WaitAsync(WaitBudget)).ExceptionMessage.Should()
                    .Contain("reached its bounded delivery capacity.");
            }
            finally
            {
                strategy.Release();
            }
        }
        finally
        {
            Directory.Delete(dataRoot, recursive: true);
        }
    }

    private static async Task<IReadOnlyList<ExecutionAuditEntry>> WaitForFillDeliveryFailuresAsync(
        ExecutionAuditTrailService auditTrail,
        string runId,
        int expected)
    {
        using var timeout = new CancellationTokenSource(WaitBudget);
        while (true)
        {
            var failures = (await auditTrail.GetAllAsync(timeout.Token))
                .Where(entry => entry.Action == "LiveRunFillDeliveryFailed" && entry.RunId == runId)
                .ToArray();
            if (failures.Length >= expected)
            {
                return failures;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }
}
