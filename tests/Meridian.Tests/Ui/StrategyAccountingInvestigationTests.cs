using FluentAssertions;
using Meridian.Execution.Events;
using Meridian.Storage.Ledger;
using Meridian.Ledger;
using Meridian.Contracts.FundStructure;
using Microsoft.Extensions.Logging.Abstractions;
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
    [Fact]
    public async Task ScopedPendingCommission_RemainsOneDollarFiftyAfterRestart_NotAfterUnverifiedPosting()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var book = new LedgerBookRecord(Guid.NewGuid(), "fund", Account, FundStructureNodeKindDto.Fund, "USD", "USD",
            Cut, Cut, AccountingPolicyId: "policy", AccountingPolicyVersion: "1");
        var scope = new TradeFillLedgerPostingContext("synthetic/v2", Guid.NewGuid(), Guid.NewGuid(), book.LedgerBookId,
            "policy", "1", 1, 2);
        var view = new TradeFillAcknowledgementView();
        var security = Guid.NewGuid();
        var first = Event("first", 0, 40m, 10m, 2m);
        var second = Event("second", 1, 70m, 11m, 1.50m);
        first = first with { State = first.State! with { AccountingSecurityId = security } };
        second = second with
        {
            State = second.State! with { AccountingSecurityId = security },
            Report = second.Report! with { AccountingSecurityId = security, Fees = 0m }
        };
        var order = new JournalOrder("O1", second.Scope, Account, "ABC", "Buy", "PartiallyFilled",
            100m, 70m, null, "strategy", "run", null, Cut, second.RecordedAt, [first, second], Attempt.ToString("N"));
        var fill = StrategyAccountingInvestigation.Project(order).Fills[1];
        var evt = new TradeExecutedEvent(fill.FillId!.Value, order.OrderId, "ABC", OrderSide.Buy, 30m, 11m, 1.50m, 0m,
            0m, Cut, Account.ToString("D"), StrategyId: "strategy", RunId: "run")
        {
            AccountingRunId = "run",
            SourceMode = "Synthetic",
            Origin = new(order.Scope, order.OrderId, Attempt, Account, "run", "strategy", null,
                PaperSessionFillRecord.ComputeCanonicalHash(second.Report!), 1.50m, 0m)
        };
        var id = Guid.NewGuid();
        var owner = Account.ToString("D");
        var entry = new JournalEntry(id, Cut, "Synthetic trade", [
            new(Guid.NewGuid(), id, Cut, new("Cash", LedgerAccountType.Asset, FinancialAccountId: owner),
                0m, 330m, "Synthetic trade", currency: new("USD", "USD", 0m, 330m, 1m)),
            new(Guid.NewGuid(), id, Cut, new("Securities", LedgerAccountType.Asset, "ABC", owner),
                330m, 0m, "Synthetic trade", currency: new("USD", "USD", 330m, 0m, 1m))
        ], new(ActivityType: "execution.trade-fill", SecurityId: security, FillId: evt.FillId, FinancialAccountId: owner,
            LedgerBook: book.LedgerBookId.ToString("D"), StrategyId: "strategy", IdempotencyKey: $"execution:{scope.PostingScope}:{evt.FillId:D}:trade",
            Tags: new Dictionary<string, string>
            {
                ["source.executionScope"] = order.Scope,
                ["source.attemptId"] = Attempt.ToString("N"),
                ["source.orderId"] = order.OrderId,
                ["source.reportHash"] = evt.Origin!.ReportHash,
                ["ledgerPosting.scope"] = scope.PostingScope,
                ["execution.cash-account"] = "Cash",
                [LedgerQuery.AccountingRunIdTag] = "run",
                [LedgerQuery.StrategyRunIdTag] = "run"
            }));
        var posting = new LedgerExecutionPosting(new(entry, scope.AggregateId, scope.PeriodId, null, null, 1, Cut,
            AccountingPolicyId: "policy", AccountingPolicyVersion: "1"), null);
        try
        {
            var options = new TradeFillPostingStoreOptions(root, scope) { CompactionRecordThreshold = 1 };
            await using (var ownerStore = new WalTradeFillPostingStore(options, NullLogger<WalTradeFillPostingStore>.Instance)
            { InvestigationView = view })
            {
                await ownerStore.AcceptAsync(evt);
            }
            await using var reopened = new WalTradeFillPostingStore(options, NullLogger<WalTradeFillPostingStore>.Instance)
            { InvestigationView = view };
            await reopened.LoadPendingAsync();
            var handoff = (await view.ReadAsync(Account, book.LedgerBookId, [evt.FillId]))!;
            var result = StrategyAccountingInvestigation.CurrentHandoff(order, Run, fill, handoff, book, [posting]);
            result!.OutstandingCommission.Should().Be("1.5");
            result.Status.Should().Be("Pending");
            result.Currency.Should().Be("USD");
            result.AcknowledgedAt.Should().BeNull();
            StrategyAccountingInvestigation.CurrentHandoff(order, Run, fill, handoff, book, [])!
                .OutstandingCommission.Should().BeNull();
            StrategyAccountingInvestigation.CurrentHandoff(order, Run, fill, handoff, book, [posting with { ReversedBy = Guid.NewGuid() }])!
                .OutstandingCommission.Should().BeNull();
            StrategyAccountingInvestigation.CurrentHandoff(order with { AttemptId = Guid.NewGuid().ToString("N") },
                Run, fill, handoff, book, [posting]).Should().BeNull();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

}
