using FluentAssertions;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>Allocation of a combined netting order's executions back to its originating orders.</summary>
public sealed class NettedOrderGroupTests
{
    [Fact]
    public void PartialFills_AllocateMonotonically_NeverPastTheRequest_AndExactlyAtTheEnd()
    {
        var group = Group(("a", 7m), ("b", 3m), ("c", 5m));
        var previous = new Dictionary<string, decimal> { ["a"] = 0m, ["b"] = 0m, ["c"] = 0m };

        for (var filled = 1m; filled <= 15m; filled++)
        {
            group.Apply(Report(filled, 10m), includeUnchanged: false);
            var allocated = new[] { "a", "b", "c" }.ToDictionary(id => id, group.AllocatedQuantity);

            allocated.Values.Sum().Should().Be(filled);
            foreach (var (id, quantity) in allocated)
            {
                quantity.Should().BeGreaterThanOrEqualTo(previous[id], "an allocation never moves back");
                quantity.Should().BeLessThanOrEqualTo(id switch { "a" => 7m, "b" => 3m, _ => 5m });
            }

            previous = allocated;
        }

        previous.Should().Equal(new Dictionary<string, decimal> { ["a"] = 7m, ["b"] = 3m, ["c"] = 5m });
    }

    [Fact]
    public void StaleReport_ChangesNothing()
    {
        var group = Group(("a", 10m), ("b", 10m));
        group.Apply(Report(12m, 10m), includeUnchanged: false).Should().HaveCount(2);

        var stale = group.Apply(Report(4m, 9m), includeUnchanged: false);

        stale.Should().BeEmpty("a report that does not advance the combined fill moves nobody");
        (group.AllocatedQuantity("a") + group.AllocatedQuantity("b")).Should().Be(12m);
    }

    [Fact]
    public void CumulativeAveragePrices_AreTurnedIntoEachOrdersOwnCumulativeAverage()
    {
        var group = Group(("a", 2m), ("b", 2m));
        group.Apply(Report(2m, 10m), includeUnchanged: false);

        // The combined average moves to 11 over 4 units, so the second pair cost 12 each.
        var reports = group.Apply(Report(4m, 11m) with { FillPriceIsCumulativeAverage = true, OrderStatus = OrderStatus.Filled },
            includeUnchanged: false);

        reports["a"].FillPrice.Should().Be(11m);
        reports["b"].FillPrice.Should().Be(11m);
        reports.Values.Should().OnlyContain(report => report.FillPriceIsCumulativeAverage &&
            report.OrderStatus == OrderStatus.Filled && report.ReportType == ExecutionReportType.Fill);
    }

    [Fact]
    public void FeesAndExecutionIdentity_AreSplitWithoutLossOrCollision()
    {
        var group = Group(("a", 1m), ("b", 1m), ("c", 1m));

        var reports = group.Apply(Report(3m, 10m) with { Commission = 1m, ExecutionId = "exec-1", OrderStatus = OrderStatus.Filled },
            includeUnchanged: false);

        reports.Values.Sum(report => report.Commission!.Value).Should().Be(1m);
        reports.Values.Select(report => report.ExecutionId).Should().OnlyHaveUniqueItems()
            .And.OnlyContain(id => id!.StartsWith("exec-1/"));
        reports.Values.Should().OnlyContain(report => report.GatewayOrderId == null);
    }

    [Fact]
    public void CancelledAfterAPartialFill_EachOrderIsCancelledWithItsOwnShare()
    {
        var group = Group(("a", 30m), ("b", 10m));
        group.Apply(Report(8m, 50m), includeUnchanged: false);

        var cancelled = group.Apply(Report(8m, 50m) with { OrderStatus = OrderStatus.Cancelled, ReportType = ExecutionReportType.Cancelled },
            includeUnchanged: false);

        cancelled["a"].Should().Match<ExecutionReport>(report =>
            report.OrderStatus == OrderStatus.Cancelled && report.FilledQuantity == 6m && report.OrderQuantity == 30m);
        cancelled["b"].Should().Match<ExecutionReport>(report =>
            report.OrderStatus == OrderStatus.Cancelled && report.FilledQuantity == 2m && report.ClientOrderId == "b");
        group.IsTerminal.Should().BeTrue();
    }

    [Fact]
    public async Task CancelOnce_SharesAConfirmedCancellation_ButSendsARefusedOrFailedOneAgain()
    {
        var group = Group(("a", 10m), ("b", 10m));
        var sent = 0;
        var answers = new Queue<Func<ExecutionReport>>(
        [
            () => throw new IOException("transport lost"),
            () => Report(0m, 10m) with { ReportType = ExecutionReportType.CancelRejected, RejectReason = "busy" },
            () => Report(0m, 10m) with { ReportType = ExecutionReportType.Cancelled, OrderStatus = OrderStatus.Cancelled }
        ]);
        Task<ExecutionReport> Cancel() => Task.FromResult(GetAnswer());
        ExecutionReport GetAnswer()
        {
            Interlocked.Increment(ref sent);
            return answers.Dequeue()();
        }

        var failed = group.CancelOnce(Cancel);
        await FluentActions.Awaiting(() => failed).Should().ThrowAsync<IOException>();

        var rejected = await group.CancelOnce(Cancel);
        rejected.ReportType.Should().Be(ExecutionReportType.CancelRejected, "a failed cancellation is sent again, not replayed");

        var confirmed = await group.CancelOnce(Cancel);
        confirmed.ReportType.Should().Be(ExecutionReportType.Cancelled, "a refused cancellation is sent again by the next sweep");

        (await group.CancelOnce(Cancel)).Should().BeSameAs(confirmed, "a confirmed cancellation is shared");
        sent.Should().Be(3);
    }

    [Fact]
    public async Task CancelOnce_SharesARequestStillInFlight()
    {
        var group = Group(("a", 10m), ("b", 10m));
        var gate = new TaskCompletionSource<ExecutionReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        Task<ExecutionReport> Cancel()
        {
            Interlocked.Increment(ref sent);
            return gate.Task;
        }

        var first = group.CancelOnce(Cancel);
        var second = group.CancelOnce(Cancel);
        gate.SetResult(Report(0m, 10m) with { ReportType = ExecutionReportType.CancelRejected });

        (await first).Should().BeSameAs(await second);
        sent.Should().Be(1);
    }

    private static NettedOrderGroup Group(params (string OrderId, decimal Quantity)[] members) =>
        new("window-1", "mnet-window-1", members);

    private static ExecutionReport Report(decimal filled, decimal price) => new()
    {
        OrderId = "broker-1",
        ClientOrderId = "mnet-window-1",
        ReportType = ExecutionReportType.PartialFill,
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        OrderStatus = OrderStatus.PartiallyFilled,
        FilledQuantity = filled,
        FillPrice = price
    };
}
