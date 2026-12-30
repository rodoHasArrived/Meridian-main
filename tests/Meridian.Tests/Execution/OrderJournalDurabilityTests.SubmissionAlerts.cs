using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using NSubstitute;
using Xunit;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;

namespace Meridian.Tests.Execution;

public sealed partial class OrderJournalDurabilityTests
{
    private const string LocalScope = "local-paper:paper";
    private const string SubmissionAlert = "Order submission outcome unknown";

    [Fact]
    public async Task Timeout_SurvivesCallerCancellationAndTwoRestarts_WithOneOrderAlertAndNoRetry()
    {
        using var caller = new CancellationTokenSource();
        _gateway.OnSubmit = _ =>
        {
            caller.Cancel();
            throw new TimeoutException("private gateway diagnostic");
        };

        var result = await _oms.PlaceOrderAsync(Order("lost"), caller.Token);

        result.RequiresOrderReconciliation.Should().BeTrue();
        result.OrderState!.Status.Should().Be(OrderStatus.PendingNew);
        // Simulate a crash before the first scan, then another after the notification was retained.
        var copy = await CopyAsync(JournalRoot);
        string alertId;
        await using (var journal = new ExecutionJournal(copy))
        {
            var retained = await journal.ReadAsync(Account);
            var dispatch = retained.Single(entry => entry.Kind == "Dispatch");
            var marker = retained.Should().ContainSingle(entry => entry.Kind == "SubmissionOutcomeUnconfirmed").Which;
            marker.AttemptId.Should().Be(dispatch.AttemptId).And.NotBeNull();
            marker.OrderId.Should().Be(dispatch.OrderId);
            marker.Detail.Should().NotBe("private gateway diagnostic");
            retained.Should().NotContain(entry => entry.Kind == "Rejected");

            var alerts = new ExecutionAlertService(journal);
            await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => alerts.ScanAsync(Account, LocalScope, (_, _) => 0)));
            var alert = (await alerts.NotificationsAsync(Account, LocalScope)).Should().ContainSingle().Which;
            alert.Title.Should().Be(SubmissionAlert);
            alert.OrderId.Should().Be("lost");
            alert.Detail.Should().Contain("Do not resubmit").And.ContainEquivalentOf("reconcile").And.NotContain("private gateway diagnostic");
            alert.Timestamp.Should().Be(marker.RecordedAt);
            alertId = alert.Id;
        }
        await using var restarted = new ExecutionJournal(copy);
        var replay = new ExecutionAlertService(restarted);
        await replay.ScanAsync(Account, LocalScope, (_, _) => 0);
        (await replay.NotificationsAsync(Account, LocalScope)).Should().ContainSingle().Which.Id.Should().Be(alertId);
        (await replay.PendingWebhookDeliveriesAsync(Account, LocalScope)).Should().ContainSingle();
        _gateway.Seen.Should().Equal("lost");
    }

    [Fact]
    public async Task SubmissionAlerts_GroupRepeatedObservationsByAccountScopeOrderAndAttempt()
    {
        var first = new ExecutionJournalEntry(1, "obs-1", LocalScope, Account, "one", "SubmissionOutcomeUnconfirmed",
            DateTimeOffset.UtcNow, AttemptId: Guid.NewGuid());
        var otherAccount = Guid.NewGuid();
        await _journal.AppendAsync(first);
        await _journal.AppendAsync(first with { EventId = "obs-2", RecordedAt = first.RecordedAt.AddSeconds(1) });
        await _journal.AppendAsync(first with { EventId = "obs-3", AttemptId = Guid.NewGuid() });
        await _journal.AppendAsync(first with { EventId = "obs-4", OrderId = "two" });
        await _journal.AppendAsync(first with { AccountId = otherAccount });
        await _journal.AppendAsync(first with { Scope = "other" });

        var alerts = new ExecutionAlertService(_journal);
        await alerts.ScanAsync(Account, LocalScope, (_, _) => 0);
        var notifications = await alerts.NotificationsAsync(Account, LocalScope);
        notifications.Select(item => item.OrderId).Should().BeEquivalentTo("one", "one", "two");
        notifications.Select(item => item.Id).Should().OnlyHaveUniqueItems();
        (await alerts.NotificationsAsync(otherAccount, LocalScope)).Should().BeEmpty();
        (await alerts.NotificationsAsync(Account, "other")).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("broker:different")]
    public async Task UncertainSubmission_UsesDispatchedScopeEvenWhenTheConnectionChanges(string? nextScope)
    {
        const string original = "broker:original";
        string? current = original;
        var gateway = Substitute.For<IExecutionGateway, IBrokerageConnectionState, IExecutionGatewayModeProvider>();
        ((IExecutionGatewayModeProvider)gateway).ExecutionMode.Returns(ExecutionMode.Paper);
        gateway.GatewayId.Returns("paper");
        gateway.IsConnected.Returns(true);
        ((IBrokerageConnectionState)gateway).ScopeIdentity.Returns(_ => current);
        gateway.StreamExecutionReportsAsync(Arg.Any<CancellationToken>()).Returns(_gateway.StreamExecutionReportsAsync());
        gateway.SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            current = nextScope;
            return Task.FromException<ExecutionReport>(new TimeoutException());
        });
        await ReplaceOmsAsync(() => CreateOms(gateway, coverage: _coverage));

        var result = await _oms.PlaceOrderAsync(Order("lost"));
        result.RequiresOrderReconciliation.Should().BeTrue(result.ErrorMessage);
        current.Should().Be(nextScope);

        var alerts = new ExecutionAlertService(_journal);
        await alerts.ScanAsync(Account, original, (_, _) => 0);
        (await alerts.NotificationsAsync(Account, original)).Should().ContainSingle().Which.OrderId.Should().Be("lost");
        (await _journal.ReadAsync()).Should().OnlyContain(entry => entry.Scope == original);
    }

    [Fact]
    public async Task LocalRefusalAndConfirmedFill_DoNotRaiseUnknownSubmissionAlerts()
    {
        _gateway.OnSubmit = _ => throw new BrokerageRequestNotSentException("not dispatched");
        (await _oms.PlaceOrderAsync(Order("unsent"))).RequiresOrderReconciliation.Should().BeFalse();
        _gateway.OnSubmit = null;
        (await _oms.PlaceOrderAsync(Order("filled"))).OrderState!.Status.Should().Be(OrderStatus.Filled);

        var alerts = new ExecutionAlertService(_journal);
        await alerts.ScanAsync(Account, LocalScope, (_, _) => 0);
        (await alerts.NotificationsAsync(Account, LocalScope)).Select(alert => alert.Title)
            .Should().BeEquivalentTo("Order admission rejected", "Order execution observed");
    }

    [Fact]
    public async Task LocalWriteFailureAfterConfirmedFill_DoesNotRaiseUnknownSubmissionAlert()
    {
        _gateway.OnSubmit = _ =>
        {
            var writes = 0;
            Wal(_journal).FlushFault = () =>
            {
                if (++writes == 2)
                    throw new IOException("The fill report was retained but the state write failed.");
            };
        };

        var result = await _oms.PlaceOrderAsync(Order("filled"));
        Wal(_journal).FlushFault = null;
        result.RequiresOrderReconciliation.Should().BeTrue();
        result.OrderState!.Status.Should().Be(OrderStatus.Filled);
        var alerts = new ExecutionAlertService(_journal);
        await alerts.ScanAsync(Account, LocalScope, (_, _) => 0);
        (await alerts.NotificationsAsync(Account, LocalScope)).Should().ContainSingle().Which.Title.Should().Be("Order execution observed");
    }

    [Fact]
    public async Task FailedUncertaintyWrite_KeepsOutcomeUnknownAndClosesAdmission()
    {
        _gateway.OnSubmit = _ =>
        {
            FailJournalFlushes(int.MaxValue);
            throw new TimeoutException();
        };

        var result = await _oms.PlaceOrderAsync(Order("lost"));
        Wal(_journal).FlushFault = null;
        result.RequiresOrderReconciliation.Should().BeTrue();
        result.OrderState!.Status.Should().Be(OrderStatus.PendingNew);
        await FluentActions.Awaiting(() => _oms.PlaceOrderAsync(Order("next"))).Should().ThrowAsync<InvalidOperationException>();
        _gateway.Seen.Should().Equal("lost");
        await FluentActions.Awaiting(async () => await _oms.DisposeAsync()).Should().ThrowAsync<IOException>();
        _oms = CreateOms(_gateway, coverage: _coverage);
    }
}
