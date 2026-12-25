using FluentAssertions;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// The order timeline states only what the retained journal and recovery state establish. A broker
/// outcome that is not established is Unknown, and an unconfirmed cancel or replace is never terminal.
/// </summary>
public sealed class OrderTimelineProjectionTests
{
    private static readonly Guid Account = Guid.Parse("6f1d2a8e-3c4b-4b8e-9a51-0c2d7e3f9b10");
    private static readonly DateTimeOffset T0 = new(2026, 12, 24, 14, 2, 11, TimeSpan.Zero);

    [Fact]
    public void AmbiguousSubmission_IsOutcomeUnknownWithTheLastConfirmedStep()
    {
        var order = Order("PendingNew", 0m, Intent(T0), Dispatch(T0.AddSeconds(1)));

        var timeline = OrderTimelineProjection.Project(order,
            ("SubmissionOutcome", "No acknowledgement has been retained; it must not be sent again."), T0.AddMinutes(5));

        timeline.Outcome.Should().Be("OutcomeUnknown");
        var ack = timeline.Steps.Single(step => step.Stage == "BrokerAcknowledgement");
        ack.Status.Should().Be("Unknown");
        ack.Detail.Should().StartWith("Outcome unknown at broker. Last confirmed: submitted at 2026-12-24 14:02:12 UTC.");
        timeline.Steps.Select(step => step.Stage).Should().Equal(
            "Intent", "Controls", "Approval", "Submission", "BrokerAcknowledgement", "Fills", "Booking");
        timeline.Steps.Single(step => step.Stage == "Booking").Should().Match<Meridian.Contracts.Workstation.OrderTimelineStepDto>(step =>
            step.Status == "NotApplicable" && step.Detail == "No fill is kept here, so there is nothing to book yet.");
    }

    [Fact]
    public void ReleasedOrder_NamesBothPrincipalsAndPartialFillsStayInProgress()
    {
        var maker = Authority("maker@fund", null);
        var order = Order("PartiallyFilled", 40m, Intent(T0), Dispatch(T0.AddSeconds(1), Authority("checker@fund", maker)),
            Report(T0.AddSeconds(2), ExecutionReportType.New, OrderStatus.Accepted, 0m),
            Report(T0.AddSeconds(3), ExecutionReportType.PartialFill, OrderStatus.PartiallyFilled, 40m));

        var timeline = OrderTimelineProjection.Project(order, null, T0.AddMinutes(5));

        timeline.Outcome.Should().Be("PartiallyFilled");
        Step(timeline, "Approval").Should().Match<Meridian.Contracts.Workstation.OrderTimelineStepDto>(step =>
            step.Status == "Recorded" && step.Detail == "Released by checker@fund; requested by maker@fund.");
        Step(timeline, "BrokerAcknowledgement").Status.Should().Be("Recorded");
        Step(timeline, "Fills").Status.Should().Be("InProgress");
        Step(timeline, "Fills").Detail.Should().StartWith("40 of 100 filled");
    }

    [Fact]
    public void RefusalBeforeDispatch_IsNotPresentedAsSentOrFilled()
    {
        var refusal = new ExecutionJournalEntry(1, "rejected:1", "default", Account, "ord-1", "Rejected", T0,
            Request: Request(), Detail: "Notional limit exceeded.");
        var order = Order("Rejected", 0m, Intent(T0), refusal);

        var timeline = OrderTimelineProjection.Project(order, null, T0.AddMinutes(5));

        timeline.Outcome.Should().Be("RefusedBeforeDispatch");
        Step(timeline, "Controls").Should().Match<Meridian.Contracts.Workstation.OrderTimelineStepDto>(step =>
            step.Status == "Refused" && step.Detail == "Refused before dispatch: Notional limit exceeded.");
        Step(timeline, "Submission").Status.Should().Be("NotApplicable");
        Step(timeline, "BrokerAcknowledgement").Status.Should().Be("NotApplicable");
        Step(timeline, "Fills").Status.Should().Be("NotApplicable");
    }

    [Fact]
    public void RefusalAfterTheDispatchEntry_IsRefusedBeforeDispatchWithItsReason()
    {
        // The last market, authority and permission checks run after the dispatch entry is written.
        // Their refusal is retained as an operation: it has a detail and no request.
        var refusal = new ExecutionJournalEntry(1, "operation:1", "default", Account, "ord-1", "Rejected", T0.AddSeconds(2),
            Detail: "Live order authority was withdrawn.");
        var order = Order("Rejected", 0m, Intent(T0), Dispatch(T0.AddSeconds(1)), refusal, State(T0.AddSeconds(3), "OrderState", OrderStatus.Rejected, 0m));

        var timeline = OrderTimelineProjection.Project(order, null, T0.AddMinutes(5));

        timeline.Outcome.Should().Be("RefusedBeforeDispatch");
        timeline.OutcomeDetail.Should().Be("Live order authority was withdrawn.");
        Step(timeline, "Controls").Status.Should().Be("Refused");
        Step(timeline, "Controls").Detail.Should().Be("Refused before dispatch: Live order authority was withdrawn.");
        Step(timeline, "Submission").Status.Should().Be("NotApplicable");
        Step(timeline, "BrokerAcknowledgement").Status.Should().Be("NotApplicable");
        Step(timeline, "Fills").Status.Should().Be("NotApplicable");
        timeline.Steps.Should().NotContain(step => step.Detail.Contains("Handed to the broker"));
    }

    [Theory]
    [InlineData("DuplicateSubmission")]
    [InlineData("Rejected")]
    public void RefusedReuseOfAnId_DoesNotTakeOnTheOtherOrdersUnknownOutcome(string kind)
    {
        var refusal = new ExecutionJournalEntry(1, "rejection:1", "default", Account, "ord-1", kind, T0, Request: Request(), Detail: "Not accepted.");

        var timeline = OrderTimelineProjection.Project(Order("Rejected", 0m, refusal),
            ("SubmissionOutcome", "The first order's acknowledgement was lost."), T0.AddMinutes(1));

        timeline.Outcome.Should().Be("RefusedBeforeDispatch");
        timeline.OutcomeDetail.Should().Be("Not accepted.");
        Step(timeline, "Controls").Status.Should().Be("Refused");
        Step(timeline, "Submission").Status.Should().Be("NotApplicable");
        timeline.Unresolved.Should().BeEmpty();
    }

    [Fact]
    public void BrokerRejection_IsNotPresentedAsARefusalBeforeDispatch()
    {
        var order = Order("Rejected", 0m, Intent(T0), Dispatch(T0.AddSeconds(1)),
            Report(T0.AddSeconds(2), ExecutionReportType.Rejected, OrderStatus.Rejected, 0m));

        var timeline = OrderTimelineProjection.Project(order, null, T0.AddMinutes(5));

        timeline.Outcome.Should().Be("Rejected");
        Step(timeline, "Submission").Detail.Should().Be("Handed to the broker connection.");
        Step(timeline, "BrokerAcknowledgement").Status.Should().Be("Refused");
    }

    [Fact]
    public void DispatchWithoutABrokerReport_DoesNotClaimTheBrokerReceivedIt()
    {
        var timeline = OrderTimelineProjection.Project(Order("PendingNew", 0m, Intent(T0), Dispatch(T0.AddSeconds(1))), null, T0.AddMinutes(5));

        Step(timeline, "Submission").Status.Should().Be("Recorded");
        Step(timeline, "Submission").Detail.Should().Contain("does not establish that the broker received the order");
    }

    [Fact]
    public void ImportedOrder_ReadsNotRecordedRatherThanNothingWasSent()
    {
        var filled = OrderTimelineProjection.Project(
            Order("Filled", 100m, State(T0, "LegacyOrder", OrderStatus.Filled, 100m)), null, T0.AddMinutes(5));
        var working = OrderTimelineProjection.Project(
            Order("Accepted", 0m, State(T0, "LegacyOrder", OrderStatus.Accepted, 0m)), null, T0.AddMinutes(5));

        foreach (var timeline in new[] { filled, working })
        {
            Step(timeline, "Submission").Status.Should().Be("NotRecorded");
            Step(timeline, "BrokerAcknowledgement").Status.Should().Be("NotRecorded");
            timeline.Steps.Should().NotContain(step => step.Detail.Contains("Nothing was sent"));
        }
        filled.Outcome.Should().Be("Filled");
        Step(filled, "Fills").Status.Should().Be("Recorded");
        Step(filled, "Fills").Detail.Should().StartWith("100 of 100 filled").And.Contain("individual fills are not retained");
        Step(working, "Fills").Status.Should().Be("NotRecorded");
    }

    [Fact]
    public void BrokerActivityOnlyOrder_CountsItsFillsWithoutClaimingAnOrderedQuantity()
    {
        var order = Order("ActivityFill", 100m, Activity(T0, "fill-1", 60m), Activity(T0.AddSeconds(1), "fill-2", 40m),
            Activity(T0.AddSeconds(1), "fill-2", 40m)) with
        { AverageFillPrice = null };

        var timeline = OrderTimelineProjection.Project(order, null, T0.AddMinutes(5));

        timeline.Outcome.Should().Be("NotRecorded", "an activity entry is not an order status");
        Step(timeline, "Submission").Status.Should().Be("NotRecorded");
        Step(timeline, "BrokerAcknowledgement").Status.Should().Be("NotRecorded");
        Step(timeline, "Fills").Status.Should().Be("Recorded");
        Step(timeline, "Fills").Detail.Should().Be("100 filled across 2 broker activity fills. The ordered quantity is not retained.");
        Step(timeline, "Fills").EventIds.Should().Equal("activity:fill-1", "activity:fill-2");
    }

    [Fact]
    public void DispatchedOrderFilledOnlyInBrokerActivity_CountsThoseFills()
    {
        var order = Order("Accepted", 40m, Intent(T0), Dispatch(T0.AddSeconds(1)),
            Report(T0.AddSeconds(2), ExecutionReportType.New, OrderStatus.Accepted, 0m), Activity(T0.AddSeconds(3), "fill-1", 40m));

        var fills = Step(OrderTimelineProjection.Project(order, null, T0.AddMinutes(5)), "Fills");

        fills.Status.Should().Be("InProgress");
        fills.Detail.Should().StartWith("40 of 100 filled").And.EndWith("across 1 broker activity fill.");
    }

    [Fact]
    public void UnconfirmedCancellation_KeepsTheOrderOpenUntilABrokerReportSettlesIt()
    {
        var events = new List<ExecutionJournalEntry>
        {
            Intent(T0), Dispatch(T0.AddSeconds(1)),
            Report(T0.AddSeconds(2), ExecutionReportType.New, OrderStatus.Accepted, 0m),
            new(1, "operation:1", "default", Account, "ord-1", "CancelOutcomeUnconfirmed", T0.AddSeconds(3))
        };

        var open = OrderTimelineProjection.Project(Order("Cancelled", 0m, [.. events]), null, T0.AddMinutes(5));
        open.Outcome.Should().Be("OutcomeUnknown", "a requested cancellation that is not confirmed cannot appear terminal");
        open.Unresolved.Should().ContainSingle().Which.Should().Contain("may still fill");

        events.Add(Report(T0.AddSeconds(4), ExecutionReportType.Cancelled, OrderStatus.Cancelled, 0m));
        var settled = OrderTimelineProjection.Project(Order("Cancelled", 0m, [.. events]), null, T0.AddMinutes(5));
        settled.Outcome.Should().Be("Cancelled");
        settled.Unresolved.Should().BeEmpty();
    }

    [Theory]
    // The broker's answer reached the journal before the failed call did.
    [InlineData("Cancel", ExecutionReportType.Cancelled, OrderStatus.Cancelled, 0, true)]
    [InlineData("Cancel", ExecutionReportType.Fill, OrderStatus.Filled, 100, true)]
    [InlineData("Cancel", ExecutionReportType.Expired, OrderStatus.Expired, 0, true)]
    [InlineData("Cancel", ExecutionReportType.CancelRejected, OrderStatus.Accepted, 0, true)]
    [InlineData("Cancel", ExecutionReportType.CancelRejected, OrderStatus.PendingCancel, 0, false)]
    [InlineData("Cancel", ExecutionReportType.PartialFill, OrderStatus.PartiallyFilled, 40, false)]
    [InlineData("Replace", ExecutionReportType.Modified, OrderStatus.Accepted, 0, true)]
    [InlineData("Replace", ExecutionReportType.ModificationRejected, OrderStatus.Accepted, 0, true)]
    [InlineData("Replace", ExecutionReportType.Fill, OrderStatus.Filled, 100, true)]
    [InlineData("Replace", ExecutionReportType.PartialFill, OrderStatus.PartiallyFilled, 40, false)]
    public void UnconfirmedCommand_IsSettledByTheBrokersAnswerOnEitherSideOfTheMarker(
        string command, ExecutionReportType type, OrderStatus status, int filled, bool settles)
    {
        foreach (var reportAt in new[] { 4, 6 })
        {
            var timeline = OrderTimelineProjection.Project(Order(status.ToString(), filled, Intent(T0), Dispatch(T0.AddSeconds(1)),
                Report(T0.AddSeconds(2), ExecutionReportType.New, OrderStatus.Accepted, 0m),
                Operation(T0.AddSeconds(3), $"{command}Intent"), Report(T0.AddSeconds(reportAt), type, status, filled),
                Operation(T0.AddSeconds(5), $"{command}OutcomeUnconfirmed")), null, T0.AddMinutes(5));

            timeline.Outcome.Should().Be(settles ? status.ToString() : "OutcomeUnknown", "the report was recorded at +{0}s", reportAt);
            timeline.Unresolved.Should().HaveCount(settles ? 0 : 1);
        }
    }

    [Fact]
    public void AnswerToAnEarlierCommand_DoesNotSettleALaterUnconfirmedOne()
    {
        var timeline = OrderTimelineProjection.Project(Order("Accepted", 0m, Intent(T0), Dispatch(T0.AddSeconds(1)),
            Operation(T0.AddSeconds(2), "CancelIntent"), Report(T0.AddSeconds(3), ExecutionReportType.CancelRejected, OrderStatus.Accepted, 0m),
            Operation(T0.AddSeconds(4), "CancelIntent"), Operation(T0.AddSeconds(5), "CancelOutcomeUnconfirmed")), null, T0.AddMinutes(5));

        timeline.Outcome.Should().Be("OutcomeUnknown");
    }

    [Fact]
    public void TerminalReport_SettlesAnUnconfirmedCancelEvenBeforeItsIntent()
    {
        var timeline = OrderTimelineProjection.Project(Order("Filled", 100m, Intent(T0), Dispatch(T0.AddSeconds(1)),
            Report(T0.AddSeconds(2), ExecutionReportType.Fill, OrderStatus.Filled, 100m),
            Operation(T0.AddSeconds(3), "CancelIntent"), Operation(T0.AddSeconds(4), "CancelOutcomeUnconfirmed")), null, T0.AddMinutes(5));

        timeline.Outcome.Should().Be("Filled");
        timeline.Unresolved.Should().BeEmpty();
    }

    [Fact]
    public void ReplacedPredecessorsCancellation_DoesNotSettleALaterUnconfirmedCancel()
    {
        var timeline = OrderTimelineProjection.Project(Order("Accepted", 0m, Intent(T0), Dispatch(T0.AddSeconds(1)),
            Operation(T0.AddSeconds(2), "ReplaceIntent"),
            Report(T0.AddSeconds(3), ExecutionReportType.Cancelled, OrderStatus.Cancelled, 0m),
            Report(T0.AddSeconds(4), ExecutionReportType.Modified, OrderStatus.Accepted, 0m),
            Operation(T0.AddSeconds(5), "CancelIntent"), Operation(T0.AddSeconds(6), "CancelOutcomeUnconfirmed")), null, T0.AddMinutes(5));

        timeline.Outcome.Should().Be("OutcomeUnknown", "the replacement is still working");
    }

    private static ExecutionJournalEntry Operation(DateTimeOffset at, string kind) =>
        new(1, $"operation:{at.Ticks}", "default", Account, "ord-1", kind, at);

    private static Meridian.Contracts.Workstation.OrderTimelineStepDto Step(Meridian.Contracts.Workstation.OrderTimelineDto timeline, string stage) =>
        timeline.Steps.Single(step => step.Stage == stage);

    private static OrderRequest Request() => new() { Symbol = "AAPL", Side = OrderSide.Buy, Type = OrderType.Market, Quantity = 100m };

    private static ExecutionJournalEntry Intent(DateTimeOffset at) =>
        new(1, "intent:1", "default", Account, "ord-1", "Intent", at, Request: Request());

    private static ExecutionJournalEntry Dispatch(DateTimeOffset at, OrderSubmissionAuthorityRecord? authority = null) =>
        new(1, "dispatch:1", "default", Account, "ord-1", "Dispatch", at, Request: Request(), Authority: authority);

    private static ExecutionJournalEntry Report(DateTimeOffset at, ExecutionReportType type, OrderStatus status, decimal filled) =>
        new(1, $"report:{at.Ticks}", "default", Account, "ord-1", type.ToString(), at, Report: new ExecutionReport
        {
            OrderId = "ord-1",
            ReportType = type,
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            OrderStatus = status,
            OrderQuantity = 100m,
            FilledQuantity = filled
        });

    private static ExecutionJournalEntry State(DateTimeOffset at, string kind, OrderStatus status, decimal filled) =>
        new(1, $"state:{at.Ticks}", "default", Account, "ord-1", kind, at, State: new OrderState
        {
            OrderId = "ord-1",
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 100m,
            FilledQuantity = filled,
            Status = status,
            CreatedAt = at
        });

    private static ExecutionJournalEntry Activity(DateTimeOffset at, string fillId, decimal quantity) =>
        new(1, $"activity:{fillId}", "default", Account, "ord-1", "ActivityFill", at,
            ActivityFill: new BrokerageFillSnapshotDto(fillId, "broker-1", "AAPL", OrderSide.Buy, quantity, 101m, at));

    private static OrderSubmissionAuthorityRecord Authority(string actor, OrderSubmissionAuthorityRecord? releasedFrom) =>
        new(OrderCommandOrigin.OperatorTicket, actor, Account, actor, "account grant", T0, null, null, "corr-1", null, releasedFrom);

    private static JournalOrder Order(string status, decimal filled, params ExecutionJournalEntry[] events) =>
        new("ord-1", "default", Account, "AAPL", "Buy", status, 100m, filled, filled > 0m ? 101.25m : null, null, null, null,
            T0, T0, events);
}
