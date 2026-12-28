using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Strategies.Models;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed class StrategyAccountingInvestigationTests
{
    private static readonly Guid Account = Guid.NewGuid();
    private static readonly Guid Attempt = Guid.NewGuid();
    private static readonly DateTimeOffset Cut = DateTimeOffset.Parse("2026-12-27T15:00:00.1234567Z");
    private static readonly StrategyRunEntry Run = new("run", "strategy", "Test", RunType.Paper,
        Cut.AddDays(-1), null, null, FundAccountId: Account);

    private static ExecutionJournalEntry Event(string id, int tick, decimal cumulative, decimal price, decimal fee) =>
        new(1, id, "local-paper:gateway", Account, "O1", "PartialFill", Cut.AddTicks(tick),
            Report: new ExecutionReport
            {
                OrderId = "O1",
                ReportType = ExecutionReportType.PartialFill,
                ExecutionId = id,
                Symbol = "ABC",
                Side = OrderSide.Buy,
                OrderStatus = OrderStatus.PartiallyFilled,
                OrderQuantity = 100m,
                FilledQuantity = cumulative,
                FillPrice = price,
                Commission = fee,
                AccountingRunId = "run",
                Timestamp = Cut
            },
            State: new OrderState
            {
                OrderId = "O1",
                Status = OrderStatus.PartiallyFilled,
                Type = OrderType.Market,
                Symbol = "ABC",
                Side = OrderSide.Buy,
                Quantity = 100m,
                FilledQuantity = cumulative,
                StrategyId = "strategy",
                AccountingRunId = "run",
                JournalAttemptId = Attempt,
                FundAccountId = Account,
                CreatedAt = Cut
            }, AttemptId: Attempt);

    [Fact]
    public async Task PassiveSnapshotHonorsTicksAndRetainsPriorAttemptsAcrossReload()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var view = new ExecutionJournalView();
        (await view.ReadAsync(Account, Cut, default)).Should().BeNull();
        Directory.Exists(root).Should().BeFalse();
        try
        {
            await using (var writer = new ExecutionJournal(root))
            {
                await writer.AppendAsync(Event("first", 0, 40m, 10m, 2m));
                await writer.AppendAsync(Event("second", 1, 70m, 11m, 1.50m));
            }
            await using var reopened = new ExecutionJournal(root) { InvestigationView = view };
            (await view.ReadAsync(Account, null, default)).Should().BeNull();
            await reopened.ReadAsync(Account); // fixture owner initializes the WAL, never the evidence reader
            var cut = await view.ReadAsync(Account, Cut, default);
            var now = await view.ReadAsync(Account, null, default);
            var first = StrategyAccountingInvestigation.Admitted(Run, cut!, default).Single();
            StrategyAccountingInvestigation.Project(first).Executed.Should().Be("40");
            var order = StrategyAccountingInvestigation.Admitted(Run, now!, default).Single();
            var result = StrategyAccountingInvestigation.Project(order);
            result.Executed.Should().Be("70");
            result.PotentiallyWorking.Should().Be("30");
            result.Fills.Select(f => f.Quantity).Should().Equal("40", "30");
            result.Fills.Select(f => f.Commission).Should().Equal("2", "1.5");
            result.Fills.Should().OnlyContain(f => f.BookingStatus == "NotChecked" && f.Fees == null);
            result.Obligations.Should().Contain("Charge evidence incomplete");
            (await view.ReadAsync(Guid.NewGuid(), null, default))!.Attempts.Should().BeEmpty();
            foreach (var other in new[] { Run with { RunId = "forged" }, Run with { RunType = RunType.Live },
                Run with { FundAccountId = Guid.NewGuid() }, Run with { RunType = RunType.Backtest } })
                StrategyAccountingInvestigation.Admitted(other, now!, default).Should().BeEmpty();
            var duplicate = order.Events[0] with { Report = order.Events[0].Report! with { FillPrice = 20m } };
            StrategyAccountingInvestigation.Project(order with { Events = [.. order.Events, duplicate] })
                .Executed.Should().BeNull();
            (await view.ReadAsync(Account, null, default))!.Revision.Should().Be(now!.Revision);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }
}
