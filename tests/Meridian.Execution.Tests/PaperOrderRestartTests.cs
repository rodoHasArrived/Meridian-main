using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Execution.Adapters;
using Meridian.Execution.Interfaces;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Storage.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Execution.Tests;

public sealed class PaperOrderRestartTests : IDisposable
{
    private const string Scope = "local-paper:paper";
    private static readonly Guid Account = Guid.Parse("d86ef1d9-d213-48ca-96e8-997d59ff421a");
    private static readonly PaperTradingGatewayOptions Options = new() { ShareDisplayedLiquidity = true };
    private readonly string _root = Path.Combine(Path.GetTempPath(), "paper-restart", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private ExecutionJournal Journal() => new(Path.Combine(_root, "journal"));

    private PaperSessionPersistenceService Sessions() => new(NullLogger<PaperSessionPersistenceService>.Instance,
        new JsonlFilePaperSessionStore(Path.Combine(_root, "sessions"), NullLogger<JsonlFilePaperSessionStore>.Instance),
        gatewayOptions: Options);

    private static PaperTradingGateway Gateway()
    {
        var feed = Substitute.For<ILiveFeedAdapter>();
        var quote = BboQuotePayload.FromUpdate(DateTimeOffset.UtcNow, "XYZ", 99, 8, 101m, 2, 1);
        feed.GetSnapshot(Arg.Any<string>()).Returns(new MarketDataSnapshot(quote, null, null));
        return new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance, null, Options, feed);
    }

    private static OrderSubmitCommand Ticket(string id, decimal limit, string? session = null, decimal quantity = 5m) =>
        new(new OrderRequest
        {
            ClientOrderId = id,
            Symbol = "XYZ",
            Quantity = quantity,
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            LimitPrice = limit,
            FundAccountId = Account
        }, OrderSubmissionAuthority.ForOperatorTicket("tester",
            new(Account, "tester", ExecutionAccountGrantSources.HttpPrincipal, DateTimeOffset.UtcNow),
            Guid.NewGuid().ToString("N"), session));

    [Fact]
    public async Task TwoRestarts_KeepOriginalAttemptsAndPartialFill_WithoutAnyNewExecution()
    {
        string session;
        IReadOnlyList<JournalOrder> before;
        await using (var gateway = Gateway())
        await using (var journal = Journal())
        await using (var sessions = Sessions())
        await using (var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            journal: journal, portfolioState: new PaperTradingPortfolio(2000m), sessionPersistence: sessions))
        {
            session = (await sessions.CreateSessionAsync(new("synthetic", "Test session"))).SessionId;
            await oms.StartAsync();
            var partial = await oms.SubmitAsync(Ticket("partial", 102m, session));
            partial.OrderState!.Status.Should().Be(OrderStatus.PartiallyFilled);
            partial.OrderState.FilledQuantity.Should().Be(2m);
            (await oms.SubmitAsync(Ticket("resting", 97m, session))).OrderState!.Status.Should().Be(OrderStatus.Accepted);
            await oms.StartAsync();
            oms.GetOpenOrders().Should().HaveCount(2);
            before = await journal.OrdersAsync(Account, scope: Scope);
            before.Should().HaveCount(2).And.NotContain(order => order.Status == "Interrupted");
        }

        for (var restart = 1; restart <= 2; restart++)
        {
            await using var gateway = Gateway();
            await using var journal = Journal();
            await using var sessions = Sessions();
            var portfolio = new PaperTradingPortfolio(2000m);
            await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
                journal: journal, portfolioState: portfolio, sessionPersistence: sessions);
            await Task.WhenAll(oms.StartAsync(), oms.StartAsync());

            var after = await journal.OrdersAsync(Account, scope: Scope, status: "Interrupted");
            after.Should().HaveCount(2);
            foreach (var order in after)
            {
                var original = before.Single(old => old.OrderId == order.OrderId);
                order.AttemptId.Should().Be(original.AttemptId);
                order.CreatedAt.Should().Be(original.CreatedAt);
                order.Quantity.Should().Be(5m);
                order.FilledQuantity.Should().Be(original.FilledQuantity);
                order.AverageFillPrice.Should().Be(original.AverageFillPrice);
                var marker = order.Events.Should().ContainSingle(e => e.Kind == "PaperOrderInterrupted").Which;
                marker.Report.Should().BeNull();
                var previous = original.Events.Last(e => e.State is not null).State!;
                marker.State!.CreatedAt.Should().Be(previous.CreatedAt);
                marker.State.Origin.Should().Be(OrderCommandOrigin.OperatorTicket);
                marker.State.JournalAttemptId.Should().Be(previous.JournalAttemptId);
                marker.State.FilledQuantity.Should().Be(previous.FilledQuantity);
                marker.State.AverageFillPrice.Should().Be(previous.AverageFillPrice);
                OrderStatusFacts.IsWorking(marker.State.Status).Should().BeFalse();
                OrderStatusFacts.IsTerminal(marker.State.Status).Should().BeTrue();
                var timeline = OrderTimelineProjection.Project(order, null, DateTimeOffset.UtcNow);
                timeline.Outcome.Should().Be("Interrupted");
                timeline.OutcomeDetail.Should().Contain("No order was resubmitted");
                timeline.Unresolved.Should().BeEmpty();
                OrderTimelineProjection.Project(order, ("SubmissionOutcome", "Broker outcome unknown"), DateTimeOffset.UtcNow)
                    .Outcome.Should().Be("OutcomeUnknown");
            }

            var receipt = await oms.SubmitAsync(Ticket("partial", 102m, session));
            receipt.Success.Should().BeTrue("the original submission succeeded");
            receipt.PaperOrderInterrupted.Should().BeTrue();
            receipt.OrderState!.Status.ToString().Should().Be("Interrupted");
            receipt.OrderState.FilledQuantity.Should().Be(2m);
            receipt.RiskWarnings.Should().BeNullOrEmpty("a restart is not a pre-trade risk warning");
            (await oms.SubmitAsync(Ticket("partial", 103m, session))).Success.Should().BeFalse();
            gateway.EvaluateSymbol("XYZ");
            oms.GetOpenOrders().Should().BeEmpty();
            oms.GetRecoveryOrders(Account).Should().BeEmpty();
            portfolio.Cash.Should().Be(2000m);
            var evidence = await journal.ReadAsync(Account);
            evidence.Count(entry => entry.Kind == "Dispatch").Should().Be(2);
            evidence.Count(entry => entry.Report is not null).Should().Be(2);
            var summary = await journal.SummaryAsync(Account, scope: Scope);
            summary.Fills.Should().Be(1);
            summary.Commissions.Should().Be(1m);
            var history = sessions.GetSession(session)!;
            history.OrderHistory.Should().HaveCount(4);
            history.OrderHistory!.Count(order => order.Status.ToString() == "Interrupted").Should().Be(2);
            history.FillHistory.Should().ContainSingle();
            (await sessions.VerifyReplayAsync(session))!.IsConsistent.Should().BeTrue();

            var alerts = new ExecutionAlertService(journal);
            await alerts.ScanAsync(Account, Scope, (_, _) => 60);
            (await alerts.NotificationsAsync(Account, Scope)).Should().NotContain(n => n.Title == "Working order needs review");
        }
    }

    [Fact]
    public async Task ReportPersistedBeforeCheckpoint_RecoversOnlyTheAcknowledgedLocalAttempt()
    {
        var otherAccount = Guid.NewGuid();
        Guid? original;
        await using (var gateway = Gateway())
        await using (var source = new ExecutionJournal(Path.Combine(_root, "source")))
        await using (var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            journal: source, portfolioState: new PaperTradingPortfolio(2000m)))
        await using (var retained = Journal())
        {
            await oms.StartAsync();
            var grant = new ExecutionAccountGrant(Account, "live-trading-engine", ExecutionAccountGrantSources.StrategyRun, DateTimeOffset.UtcNow);
            var ticket = await oms.SubmitAsync(new OrderSubmitCommand(
                Ticket("shared", 102m).Order with { StrategyId = "study" },
                OrderSubmissionAuthority.ForStrategyRun("live-trading-engine", grant, "simulation-run")));
            ticket.Success.Should().BeTrue(ticket.ErrorMessage);
            original = ticket.OrderState!.JournalAttemptId;
            foreach (var entry in (await source.ReadAsync(Account)).Where(e => e.AttemptId == original))
            {
                // Simulate a crash after the report but before its corresponding OrderState.
                if (entry.State is null)
                    await retained.AppendAsync(entry);
                // Even with an identical client ID and attempt, the broker scopes are independent.
                await retained.AppendAsync(entry with { Scope = "broker:live:one" });
                await retained.AppendAsync(entry with { Scope = "broker:paper:one" });
                await retained.AppendAsync(entry with
                {
                    AccountId = otherAccount,
                    Request = entry.Request is null ? null : entry.Request with { FundAccountId = otherAccount },
                    Report = entry.Report is null ? null : entry.Report with { BrokerAccountId = "external" },
                    State = entry.State is null ? null : entry.State with { FundAccountId = otherAccount }
                });
            }
        }

        await using var next = Gateway();
        await using var journal = Journal();
        await using var restarted = new OrderManagementSystem(next, NullLogger<OrderManagementSystem>.Instance, journal: journal);
        await restarted.StartAsync();
        var marker = (await journal.ReadAsync()).Should().ContainSingle(e => e.Kind == "PaperOrderInterrupted").Which;
        marker.Scope.Should().Be(Scope);
        marker.AccountId.Should().Be(Account);
        marker.AttemptId.Should().Be(original);
        marker.State!.Origin.Should().Be(OrderCommandOrigin.StrategyRun);
        marker.State.RunId.Should().Be("simulation-run");
        marker.State.StrategyId.Should().Be("study");
        marker.State.FilledQuantity.Should().Be(2m);
        marker.State.AverageFillPrice.Should().Be(101m);
        marker.State.Status.Should().Be(OrderStatus.Interrupted);
        (await journal.OrdersAsync(Account, scope: "broker:live:one")).Single().Status.Should().Be("PartiallyFilled");
        (await journal.OrdersAsync(Account, scope: "broker:paper:one")).Single().Status.Should().Be("PartiallyFilled");
        restarted.GetOpenOrders().Should().BeEmpty();
    }

    [Fact]
    public async Task SameScopedIntentAfterRestart_ReportsInterruptionWithoutChangingTheOriginalClaim()
    {
        var options = new OrderManagementSystemOptions
        {
            PaperIntentScope = new() { TenantId = "tenant", CompanyId = "company", FundAccountId = Account }
        };
        var intent = new OrderIntent(Guid.NewGuid(), "tenant", "company", Account, "tester",
            Ticket("intent", 102m).Order with { Type = OrderType.Market, TimeInForce = TimeInForce.Day, LimitPrice = null });
        IReadOnlyList<string>? originalWarnings = null;
        for (var pass = 0; pass <= 1; pass++)
        {
            await using var gateway = Gateway();
            await using var journal = Journal();
            await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
                journal: journal, portfolioState: new PaperTradingPortfolio(2000m), options: options,
                orderIntentHistory: new FileOperationalCaseHistoryStore(_root));
            await oms.StartAsync();
            var receipt = await oms.SubmitIntentAsync(intent);
            receipt.Success.Should().BeTrue(receipt.ErrorMessage);
            receipt.OrderState!.FilledQuantity.Should().Be(2m);
            receipt.OrderState.Status.Should().Be(pass == 0 ? OrderStatus.PartiallyFilled : OrderStatus.Interrupted);
            receipt.PaperOrderInterrupted.Should().Be(pass == 1);
            if (pass == 0)
            {
                originalWarnings = receipt.RiskWarnings;
                continue;
            }
            receipt.RiskWarnings.Should().BeEquivalentTo(originalWarnings);
            receipt.IntentId.Should().Be(intent.IntentId);
            var conflict = await oms.SubmitIntentAsync(intent with { Terms = intent.Terms with { Quantity = 6m } });
            conflict.IntentStatus.Should().Be(OrderIntentStatus.Conflict);
            (await journal.ReadAsync(Account)).Should().ContainSingle(e => e.Kind == "Dispatch");
            oms.GetOpenOrders().Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData("cancel", OrderStatus.Cancelled)]
    [InlineData("cancel-checkpoint", OrderStatus.Cancelled)]
    [InlineData("fill", OrderStatus.Filled)]
    [InlineData("replace", OrderStatus.Interrupted)]
    [InlineData("unconfirmed-replace", OrderStatus.Interrupted)]
    public async Task CrashBeforeStateOrSessionCheckpoint_UsesOnlyConfirmedLocalEvidence(string action, OrderStatus expected)
    {
        string session;
        await using (var gateway = Gateway())
        await using (var journal = Journal())
        await using (var sessions = Sessions())
        await using (var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            journal: journal, portfolioState: new PaperTradingPortfolio(2000m), sessionPersistence: sessions))
        {
            session = (await sessions.CreateSessionAsync(new("synthetic", "Test session"))).SessionId;
            await oms.StartAsync();
            var ticket = Ticket("checkpoint", 97m, session);
            var previous = (await oms.SubmitAsync(ticket)).OrderState!;
            previous.Status.Should().Be(OrderStatus.Accepted);
            var attempt = previous.JournalAttemptId;
            var time = DateTimeOffset.UtcNow;
            ExecutionReport report;
            if (action == "fill")
            {
                var accepted = (await journal.ReadAsync(Account)).Single(e => e.Report is not null).Report!;
                report = accepted with
                {
                    ReportType = ExecutionReportType.Fill,
                    OrderStatus = OrderStatus.Filled,
                    LastFillQuantity = 5m,
                    FilledQuantity = 5m,
                    FillPrice = 96m,
                    ExecutionId = "fill-1",
                    Timestamp = time
                };
            }
            else if (action is "replace" or "unconfirmed-replace")
            {
                var replacement = new OrderModification { NewQuantity = 8m, NewLimitPrice = 96m };
                await journal.AppendAsync(new(1, "change", Scope, Account, "checkpoint", "ReplaceIntent", time,
                    Modification: replacement, AttemptId: attempt));
                report = await gateway.ModifyOrderAsync("checkpoint", replacement);
            }
            else
            {
                report = await gateway.CancelOrderAsync("checkpoint");
            }
            if (action != "unconfirmed-replace")
                await journal.AppendAsync(new(1, "confirmed", Scope, Account, "checkpoint", report.ReportType.ToString(),
                    report.Timestamp, Report: report, AttemptId: attempt));
            if (action == "cancel-checkpoint")
                await journal.AppendAsync(new(1, "terminal", Scope, Account, "checkpoint", "OrderState", report.Timestamp,
                    State: previous with { Status = OrderStatus.Cancelled, LastUpdatedAt = report.Timestamp }, AttemptId: attempt));
        }

        for (var pass = 0; pass < 2; pass++)
        {
            await using var gateway = Gateway();
            await using var journal = Journal();
            await using var sessions = Sessions();
            await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
                journal: journal, portfolioState: new PaperTradingPortfolio(2000m), sessionPersistence: sessions);
            await oms.StartAsync();
            var order = (await journal.OrdersAsync(Account, scope: Scope)).Single();
            order.Status.Should().Be(expected.ToString());
            order.Quantity.Should().Be(action == "replace" ? 8m : 5m);
            order.Events.Count(e => e.Kind == "PaperOrderInterrupted").Should().Be(expected == OrderStatus.Interrupted ? 1 : 0);
            order.Events.Should().ContainSingle(e => e.Kind == "Dispatch");
            if (action == "fill")
            {
                order.FilledQuantity.Should().Be(5m);
                order.AverageFillPrice.Should().Be(96m);
            }
            var receipt = await oms.SubmitAsync(Ticket("checkpoint", 97m, session));
            receipt.OrderState!.Status.Should().Be(expected);
            receipt.OrderState.LimitPrice.Should().Be(action == "replace" ? 96m : 97m);
            var sessionHistory = sessions.GetSession(session)!.OrderHistory!;
            sessionHistory.Should().HaveCount(2);
            sessionHistory.Last().Status.Should().Be(expected);
            oms.GetOpenOrders().Should().BeEmpty();
        }
    }

    [Fact]
    public async Task DurableInterruptionWithoutSessionUpdate_RepairsTheSessionOnceOnNextStart()
    {
        string id;
        await using (var gateway = Gateway())
        await using (var journal = Journal())
        await using (var sessions = Sessions())
        await using (var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            journal: journal, portfolioState: new PaperTradingPortfolio(2000m), sessionPersistence: sessions))
        {
            id = (await sessions.CreateSessionAsync(new("synthetic", "Test session"))).SessionId;
            await oms.StartAsync();
            (await oms.SubmitAsync(Ticket("repair", 97m, id))).OrderState!.Status.Should().Be(OrderStatus.Accepted);
        }
        // Leave the two histories at the boundary between the two durable appends.
        await using (var gateway = Gateway())
        await using (var journal = Journal())
        await using (var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance, journal: journal))
        {
            await oms.StartAsync();
            (await journal.ReadAsync(Account)).Should().ContainSingle(e => e.Kind == "PaperOrderInterrupted");
        }
        await using var next = Gateway();
        await using var restored = Journal();
        await using var repaired = Sessions();
        await using var started = new OrderManagementSystem(next, NullLogger<OrderManagementSystem>.Instance,
            journal: restored, sessionPersistence: repaired);
        await started.StartAsync();
        await started.StartAsync();
        (await restored.ReadAsync(Account)).Should().ContainSingle(e => e.Kind == "PaperOrderInterrupted");
        repaired.GetSession(id)!.OrderHistory!.Select(s => s.Status).Should().Equal(OrderStatus.Accepted, OrderStatus.Interrupted);
    }

    [Fact]
    public async Task Restart_DoesNotInterruptTerminalOrdersOrInventOutcomesForUnconfirmedSubmissions()
    {
        await using (var gateway = Gateway())
        await using (var journal = Journal())
        await using (var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            journal: journal, portfolioState: new PaperTradingPortfolio(2000m)))
        {
            await oms.StartAsync();
            await oms.SubmitAsync(Ticket("cancelled", 97m));
            (await oms.CancelOrderAsync("cancelled")).Success.Should().BeTrue();
            (await oms.SubmitAsync(Ticket("filled", 102m, quantity: 2m))).OrderState!.Status.Should().Be(OrderStatus.Filled);
            var lost = Guid.NewGuid();
            await journal.AppendAsync(new(1, "lost", Scope, Account, "lost", "Dispatch", DateTimeOffset.UtcNow,
                Request: Ticket("lost", 97m).Order, AttemptId: lost));
            await journal.AppendAsync(new(1, "unknown", Scope, Account, "lost", "SubmissionOutcomeUnconfirmed", DateTimeOffset.UtcNow,
                AttemptId: lost));
        }
        await using var next = Gateway();
        await using var retained = Journal();
        await using var started = new OrderManagementSystem(next, NullLogger<OrderManagementSystem>.Instance, journal: retained);
        await started.StartAsync();
        (await retained.ReadAsync()).Should().NotContain(e => e.Kind == "PaperOrderInterrupted");
    }
}
