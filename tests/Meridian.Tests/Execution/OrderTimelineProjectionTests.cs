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
        timeline.Steps.Single(step => step.Stage == "Booking").Status.Should().Be("NotChecked");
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

    private static OrderSubmissionAuthorityRecord Authority(string actor, OrderSubmissionAuthorityRecord? releasedFrom) =>
        new(OrderCommandOrigin.OperatorTicket, actor, Account, actor, "account grant", T0, null, null, "corr-1", null, releasedFrom);

    private static JournalOrder Order(string status, decimal filled, params ExecutionJournalEntry[] events) =>
        new("ord-1", "default", Account, "AAPL", "Buy", status, 100m, filled, filled > 0m ? 101.25m : null, null, null, null,
            T0, T0, events);
}
