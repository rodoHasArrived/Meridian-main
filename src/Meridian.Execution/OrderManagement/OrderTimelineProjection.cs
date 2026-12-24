using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;

namespace Meridian.Execution.OrderManagement;

/// <summary>
/// Projects one order's retained execution journal and recovery state into the stages an operator
/// asks about: why it exists, what admitted it, who released it, whether it reached the broker and
/// what came back. Nothing is inferred as complete. Where the broker outcome is not established, the
/// stage and the order's outcome are <c>Unknown</c>, never success or failure.
/// </summary>
public static class OrderTimelineProjection
{
    private static readonly HashSet<string> ReportKinds = new(Enum.GetNames<ExecutionReportType>(), StringComparer.Ordinal);

    /// <param name="order">The order as the execution journal retains it.</param>
    /// <param name="recoveryDetail">
    /// The recovery wording for this order when the OMS holds it as awaiting broker evidence, and the
    /// uncertainty it names (for example <c>SubmissionOutcome</c>); null when it is not awaiting evidence.
    /// </param>
    /// <param name="asOf">When the projection was read.</param>
    public static OrderTimelineDto Project(JournalOrder order, (string Uncertainty, string Detail)? recoveryDetail, DateTimeOffset asOf)
    {
        ArgumentNullException.ThrowIfNull(order);
        var events = order.Events.OrderBy(static entry => entry.RecordedAt).ToArray();
        var intent = events.FirstOrDefault(static entry => entry.Kind == "Intent");
        var dispatch = events.FirstOrDefault(static entry => entry.Kind == "Dispatch");
        var preflightRefusal = dispatch is null
            ? events.LastOrDefault(static entry => entry.Kind == "Rejected" && entry.Request is not null)
            : null;
        var reports = events.Where(static entry => entry.Report is not null && ReportKinds.Contains(entry.Kind)).ToArray();
        var acknowledgement = reports.FirstOrDefault(static entry => entry.Report!.ReportType is not
            (ExecutionReportType.Rejected or ExecutionReportType.CancelRejected or ExecutionReportType.ModificationRejected));
        var brokerRejection = reports.FirstOrDefault(static entry => entry.Report!.ReportType == ExecutionReportType.Rejected);
        var fills = reports.Where(static entry => entry.Report!.ReportType is ExecutionReportType.Fill or ExecutionReportType.PartialFill).ToArray();
        var lastState = events.LastOrDefault(static entry => entry.State is not null)?.State;

        var steps = new List<OrderTimelineStepDto>
        {
            IntentStep(order, intent ?? dispatch ?? preflightRefusal),
            ControlsStep(dispatch, preflightRefusal),
            ApprovalStep(order, dispatch, lastState),
            SubmissionStep(dispatch, preflightRefusal),
            AcknowledgementStep(dispatch, acknowledgement, brokerRejection, recoveryDetail),
            FillsStep(order, dispatch, fills),
            new("Booking", "NotChecked", null,
                "This view does not read the ledger. Open the order's execution journal entries in Accounting to see how its fills were booked.", [])
        };

        var unresolved = Unresolved(events, recoveryDetail);
        var (outcome, outcomeDetail) = recoveryDetail is { } recovery
            ? ("OutcomeUnknown", recovery.Detail)
            : unresolved.Count > 0
                ? ("OutcomeUnknown", unresolved[0])
                : preflightRefusal is not null
                    ? ("RefusedBeforeDispatch", preflightRefusal.Detail ?? "Pre-trade controls refused the order before it was sent.")
                    : (order.Status, $"Last processed status: {order.Status}. This is the status retained here, not a fresh read from the broker.");

        return new OrderTimelineDto(order.OrderId, order.AccountId, order.Symbol, order.Side,
            Exact(order.Quantity), Exact(order.FilledQuantity), order.Status, outcome, outcomeDetail, steps, unresolved, asOf);
    }

    private static OrderTimelineStepDto IntentStep(JournalOrder order, ExecutionJournalEntry? entry)
    {
        if (entry is null)
            return new("Intent", "NotRecorded", null, "No intent or dispatch request is retained for this order.", []);
        var source = order.StrategyId is { Length: > 0 } strategy
            ? $"Placed by strategy {strategy}{(order.RunId is { Length: > 0 } run ? $" (run {run})" : string.Empty)}."
            : "Entered by an operator.";
        var rationale = order.Rationale is { Length: > 0 } reason ? $" Reason given: {reason}" : " No reason was given.";
        return new("Intent", "Recorded", entry.RecordedAt,
            $"{source} {order.Side} {Exact(order.Quantity)} {order.Symbol}.{rationale}", [entry.EventId]);
    }

    private static OrderTimelineStepDto ControlsStep(ExecutionJournalEntry? dispatch, ExecutionJournalEntry? refusal)
    {
        if (refusal is not null)
            return new("Controls", "Refused", refusal.RecordedAt,
                refusal.Detail is { Length: > 0 } detail ? $"Refused before dispatch: {detail}" : "Refused before dispatch.", [refusal.EventId]);
        if (dispatch is not null)
            return new("Controls", "Recorded", dispatch.RecordedAt,
                "Admitted: the order was dispatched, which happens only after pre-trade controls admit it. The rule-by-rule verdict is in the audit trail.",
                [dispatch.EventId]);
        return new("Controls", "NotRecorded", null, "No admission or refusal is retained.", []);
    }

    private static OrderTimelineStepDto ApprovalStep(JournalOrder order, ExecutionJournalEntry? dispatch, OrderState? lastState)
    {
        if (dispatch is null && (lastState?.Status == OrderStatus.AwaitingApproval || order.Status == nameof(OrderStatus.AwaitingApproval)))
            return new("Approval", "InProgress", null, "Awaiting approval. Nothing has been sent to the broker.", []);
        if (dispatch?.Authority is { ReleasedFrom: { } maker } checker)
            return new("Approval", "Recorded", dispatch.RecordedAt,
                $"Released by {checker.Actor}; requested by {maker.Actor}.", [dispatch.EventId]);
        if (dispatch?.Authority is { } authority)
            return new("Approval", "NotApplicable", dispatch.RecordedAt,
                $"No separate release is retained. Submitted by {authority.Actor} ({authority.Origin}){(authority.GrantSource is { Length: > 0 } grant ? $" under {grant}" : string.Empty)}.",
                [dispatch.EventId]);
        return new("Approval", "NotRecorded", null, "No submission authority is retained for this order.", []);
    }

    private static OrderTimelineStepDto SubmissionStep(ExecutionJournalEntry? dispatch, ExecutionJournalEntry? refusal)
    {
        if (dispatch is not null)
            return new("Submission", "Recorded", dispatch.RecordedAt, "Handed to the broker connection.", [dispatch.EventId]);
        return refusal is not null
            ? new("Submission", "NotApplicable", null, "Not sent: the order was refused before dispatch.", [])
            : new("Submission", "NotRecorded", null, "No dispatch is retained.", []);
    }

    private static OrderTimelineStepDto AcknowledgementStep(
        ExecutionJournalEntry? dispatch,
        ExecutionJournalEntry? acknowledgement,
        ExecutionJournalEntry? rejection,
        (string Uncertainty, string Detail)? recovery)
    {
        if (dispatch is null)
            return new("BrokerAcknowledgement", "NotApplicable", null, "Nothing was sent to the broker.", []);
        if (recovery is { Uncertainty: "SubmissionOutcome" } submission)
            return new("BrokerAcknowledgement", "Unknown", null,
                $"Outcome unknown at broker. Last confirmed: submitted at {Time(dispatch.RecordedAt)}. {submission.Detail}", [dispatch.EventId]);
        if (rejection is not null && (acknowledgement is null || rejection.RecordedAt <= acknowledgement.RecordedAt))
            return new("BrokerAcknowledgement", "Refused", rejection.RecordedAt, "Rejected by the broker.", [rejection.EventId]);
        if (acknowledgement is not null)
            return new("BrokerAcknowledgement", "Recorded", acknowledgement.RecordedAt,
                $"The broker reported {acknowledgement.Kind}.", [acknowledgement.EventId]);
        return new("BrokerAcknowledgement", "InProgress", null,
            $"Submitted at {Time(dispatch.RecordedAt)}; no broker report is retained yet.", [dispatch.EventId]);
    }

    private static OrderTimelineStepDto FillsStep(JournalOrder order, ExecutionJournalEntry? dispatch, IReadOnlyList<ExecutionJournalEntry> fills)
    {
        if (dispatch is null)
            return new("Fills", "NotApplicable", null, "Nothing was sent, so nothing can fill.", []);
        var ids = fills.Select(static entry => entry.EventId).ToArray();
        if (fills.Count == 0)
            return new("Fills", "NotRecorded", null, "No fill is retained.", []);
        var average = order.AverageFillPrice is { } price ? $" at an average of {Exact(price)}" : string.Empty;
        var detail = $"{Exact(order.FilledQuantity)} of {Exact(order.Quantity)} filled{average} across {fills.Count} {(fills.Count == 1 ? "report" : "reports")}.";
        return new("Fills", order.FilledQuantity >= order.Quantity ? "Recorded" : "InProgress", fills[^1].RecordedAt, detail, ids);
    }

    private static List<string> Unresolved(IReadOnlyList<ExecutionJournalEntry> events, (string Uncertainty, string Detail)? recovery)
    {
        var unresolved = new List<string>();
        if (recovery is { } open && open.Uncertainty != "SubmissionOutcome")
            unresolved.Add(open.Detail);

        // An unconfirmed cancel or replace stays open until a later broker report settles it.
        AddUnconfirmed(events, "CancelOutcomeUnconfirmed",
            [ExecutionReportType.Cancelled, ExecutionReportType.CancelRejected, ExecutionReportType.Fill, ExecutionReportType.Expired],
            "A cancellation was requested and the broker has not confirmed it. The order may still fill.", unresolved);
        AddUnconfirmed(events, "ReplaceOutcomeUnconfirmed",
            [ExecutionReportType.Modified, ExecutionReportType.ModificationRejected],
            "A replace was requested and the broker has not confirmed whether it took effect.", unresolved);
        if (events.LastOrDefault(static entry => entry.Report is not null)?.Report?.ReportType == ExecutionReportType.ModificationPending)
            unresolved.Add("The broker reported an amendment as pending; it may have reached the broker and needs reconciliation.");
        return unresolved.Distinct(StringComparer.Ordinal).ToList();
    }

    private static void AddUnconfirmed(IReadOnlyList<ExecutionJournalEntry> events, string kind, ExecutionReportType[] settledBy,
        string text, List<string> unresolved)
    {
        var marker = events.LastOrDefault(entry => entry.Kind == kind);
        if (marker is null)
            return;
        var settled = events.Any(entry => entry.RecordedAt > marker.RecordedAt && entry.Report is { } report && settledBy.Contains(report.ReportType));
        if (!settled)
            unresolved.Add(text);
    }

    private static string Exact(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);

    private static string Time(DateTimeOffset value) => value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
}
