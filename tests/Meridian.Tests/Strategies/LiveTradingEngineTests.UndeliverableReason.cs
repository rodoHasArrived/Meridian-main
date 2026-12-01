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
        // While fill 1 holds the run's fill handler, the run absorbs between one and three more
        // reports: the engine's run channel (capacity 1) always holds one, and depending on when
        // its delivery worker is scheduled the worker may also have moved one into the session
        // inbox (capacity 1) and be holding another in a pending write. Five more fills therefore
        // always overflow and the last one is always rejected. Which fill is rejected first
        // depends on scheduling, so the assertions key on rejection order, not a fixed fill.
        const int orderCount = 6;
        var dataRoot = Path.Combine(Path.GetTempPath(), $"engine-undeliverable-reason-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataRoot);
        var repository = new InMemoryRunRepository();
        var hub = new LiveMarketEventHub();
        var cache = new LiveMarketDataCache();
        var gateway = new ControllableExecutionGateway();
        var strategy = new BlockingFillLiveStrategy("undeliverable-reason-strategy", orderCount);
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
            await PublishTradesUntilAsync(hub, cache, "AAPL", 100m, () => gateway.Requests.Count == orderCount);
            var requests = gateway.Requests.ToArray();

            try
            {
                // Fill 1 holds the run's fill handler, so the session drains nothing further.
                await gateway.PublishAsync(BuildFill(requests[0]));
                await strategy.FillHandlerEntered.Task.WaitAsync(WaitBudget);
                foreach (var request in requests.Skip(1))
                {
                    await gateway.PublishAsync(BuildFill(request));
                }

                // The pump accounts reports one at a time in order, so once the last fill's
                // failure is retained every earlier rejection is too. The run cannot retire
                // meanwhile: its event loop is held inside fill 1's handler until the finally
                // block below releases it.
                var failures = await WaitForFillDeliveryFailuresAsync(
                    auditTrail,
                    run.RunId,
                    requests[^1].ClientOrderId);
                var rejectedIndexes = Enumerable.Range(0, orderCount)
                    .Where(index => failures.Any(entry => entry.OrderId == requests[index].ClientOrderId))
                    .ToArray();
                var firstRejected = rejectedIndexes.Min();

                firstRejected.Should().BeInRange(2, orderCount - 2,
                    "the run absorbs at least one and at most three reports behind the held fill");
                rejectedIndexes.Should().Equal(
                    Enumerable.Range(firstRejected, orderCount - firstRejected),
                    "once a report overflows, every later report finds report admission closed");
                failures.Should().HaveCount(rejectedIndexes.Length);

                // The first rejection found the run's inbox full while admission was still open.
                failures.Should().ContainSingle(entry => entry.OrderId == requests[firstRejected].ClientOrderId)
                    .Which.Message.Should().EndWith($"Run '{run.RunId}' reached its bounded delivery capacity.");
                // Accounting it closed the run's report admission, so each later report says so.
                foreach (var index in rejectedIndexes.Skip(1))
                {
                    failures.Should().ContainSingle(entry => entry.OrderId == requests[index].ClientOrderId)
                        .Which.Message.Should().EndWith(
                            $"Run '{run.RunId}' closed report admission before the report reached its session.");
                }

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
        string? lastOrderId)
    {
        using var timeout = new CancellationTokenSource(WaitBudget);
        while (true)
        {
            var failures = (await auditTrail.GetAllAsync(timeout.Token))
                .Where(entry => entry.Action == "LiveRunFillDeliveryFailed" && entry.RunId == runId)
                .ToArray();
            if (failures.Any(entry => entry.OrderId == lastOrderId))
            {
                return failures;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }
}
