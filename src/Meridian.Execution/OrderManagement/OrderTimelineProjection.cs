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
    /// <param name="booking">What the ledger and the posting handoff retain for the order; null when neither was read.</param>
    public static OrderTimelineDto Project(JournalOrder order, (string Uncertainty, string Detail)? recoveryDetail, DateTimeOffset asOf,
        OrderBookingEvidence? booking = null)
    {
        ArgumentNullException.ThrowIfNull(order);
        var events = order.Events.OrderBy(static entry => entry.RecordedAt).ToArray();
        var intent = events.FirstOrDefault(static entry => entry.Kind == "Intent");
        var dispatch = events.FirstOrDefault(static entry => entry.Kind == "Dispatch");
        var activityFills = events.Where(static entry => entry.ActivityFill is not null)
            .DistinctBy(static entry => entry.ActivityFill!.FillId).ToArray();
        var brokerEvidence = activityFills.Length > 0 || events.Any(static entry => entry.Report is not null);

        // The dispatch entry is written before the last market, authority and permission checks. A local
        // refusal, before or after that entry, carries no broker report and proves the order was not sent.
        var refusal = brokerEvidence
            ? null
            : events.LastOrDefault(entry => entry.Report is null
                && (entry.Kind == "Rejected" || entry.Kind == "DuplicateSubmission" && dispatch is null));
        // What the OMS still awaits is keyed by order ID. An attempt refused without a dispatch of its own
        // is not that order, only another use of the same ID.
        if (refusal is not null && dispatch is null)
            recoveryDetail = null;
        var sent = refusal is null ? dispatch : null;

        // An order retained from an intent has a dispatch entry whenever it was sent. An order imported
        // from retained state or broker activity has none, so a missing entry says nothing there.
        var notSent = refusal is not null || (dispatch is null && !brokerEvidence && !events.Any(static entry => entry.Kind == "LegacyOrder")
            && (intent is not null || order.Status == nameof(OrderStatus.AwaitingApproval)));
        var reports = events.Where(static entry => entry.Report is not null && ReportKinds.Contains(entry.Kind)).ToArray();
        var acknowledgement = reports.FirstOrDefault(static entry => entry.Report!.ReportType is not
            (ExecutionReportType.Rejected or ExecutionReportType.CancelRejected or ExecutionReportType.ModificationRejected));
        var brokerRejection = reports.FirstOrDefault(static entry => entry.Report!.ReportType == ExecutionReportType.Rejected);
        var fills = reports.Where(static entry => entry.Report!.ReportType is ExecutionReportType.Fill or ExecutionReportType.PartialFill).ToArray();
        var lastState = events.LastOrDefault(static entry => entry.State is not null)?.State;

        var (bookingStep, fillBookings) = OrderBookingProjection.Project(order, booking);
        var steps = new List<OrderTimelineStepDto>
        {
            IntentStep(order, intent ?? dispatch ?? refusal),
            ControlsStep(dispatch, refusal),
            ApprovalStep(order, dispatch, lastState),
            SubmissionStep(sent, refusal, notSent, brokerEvidence),
            AcknowledgementStep(sent, notSent, acknowledgement, brokerRejection, activityFills, recoveryDetail),
            FillsStep(order, events, notSent, fills, activityFills),
            bookingStep
        };

        // Only the local simulator can lose a resting remainder on restart. Explicit broker
        // recovery evidence always takes precedence, even if client order IDs were reused.
        var interruption = recoveryDetail is null && order.Status == nameof(OrderStatus.Interrupted) &&
            order.Scope.StartsWith("local-paper:", StringComparison.Ordinal)
            ? events.LastOrDefault(e => e.Kind == "PaperOrderInterrupted" && e.State?.Status == OrderStatus.Interrupted)
            : null;
        var unresolved = interruption is null ? Unresolved(events, recoveryDetail) : [];
        var (outcome, outcomeDetail) = recoveryDetail is { } recovery
            ? ("OutcomeUnknown", recovery.Detail)
            : unresolved.Count > 0
                ? ("OutcomeUnknown", unresolved[0])
                : refusal is not null
                    ? ("RefusedBeforeDispatch", refusal.Detail ?? "Pre-trade controls refused the order before it was sent.")
                    : lastState is null && reports.Length == 0 && activityFills.Length > 0
                    ? ("NotRecorded", "Broker activity reports fills for this order. No order status is retained here.")
                    : (order.Status, interruption?.Detail ?? $"Last processed status: {order.Status}. This is the status retained here, not a fresh read from the broker.");

        return new OrderTimelineDto(order.OrderId, order.AccountId, order.Symbol, order.Side,
            Exact(order.Quantity), Exact(order.FilledQuantity), order.Status, outcome, outcomeDetail, steps, unresolved, asOf)
        { Booking = fillBookings };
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
                "Admitted: a dispatch entry is retained, which is written only after pre-trade controls admit the order. The rule-by-rule verdict is in the audit trail.",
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

    private static OrderTimelineStepDto SubmissionStep(ExecutionJournalEntry? sent, ExecutionJournalEntry? refusal, bool notSent, bool brokerEvidence)
    {
        if (refusal is not null)
            return new("Submission", "NotApplicable", null, "Not sent: the order was refused before dispatch.", []);
        if (sent is not null)
            return new("Submission", "Recorded", sent.RecordedAt, brokerEvidence
                ? "Handed to the broker connection."
                : "Dispatch was recorded. No broker report is retained, so this does not establish that the broker received the order.",
                [sent.EventId]);
        return notSent
            ? new("Submission", "NotApplicable", null, "Not sent: no dispatch is retained for this order.", [])
            : new("Submission", "NotRecorded", null, "No dispatch is retained, so when or whether it was sent from here is not known.", []);
    }

    private static OrderTimelineStepDto AcknowledgementStep(
        ExecutionJournalEntry? sent,
        bool notSent,
        ExecutionJournalEntry? acknowledgement,
        ExecutionJournalEntry? rejection,
        IReadOnlyList<ExecutionJournalEntry> activityFills,
        (string Uncertainty, string Detail)? recovery)
    {
        if (notSent)
            return new("BrokerAcknowledgement", "NotApplicable", null, "Nothing was sent to the broker.", []);
        if (recovery is { Uncertainty: "SubmissionOutcome" } submission)
            return sent is null
                ? new("BrokerAcknowledgement", "Unknown", null, $"Outcome unknown at broker. {submission.Detail}", [])
                : new("BrokerAcknowledgement", "Unknown", null,
                    $"Outcome unknown at broker. Last confirmed: submitted at {Time(sent.RecordedAt)}. {submission.Detail}", [sent.EventId]);
        if (rejection is not null && (acknowledgement is null || rejection.RecordedAt <= acknowledgement.RecordedAt))
            return new("BrokerAcknowledgement", "Refused", rejection.RecordedAt, "Rejected by the broker.", [rejection.EventId]);
        if (acknowledgement is not null)
            return new("BrokerAcknowledgement", "Recorded", acknowledgement.RecordedAt,
                $"The broker reported {acknowledgement.Kind}.", [acknowledgement.EventId]);
        if (activityFills.Count > 0)
            return new("BrokerAcknowledgement", "NotRecorded", null,
                "No acknowledgement is retained, but broker activity reports fills for this order.", Ids(activityFills));
        return sent is null
            ? new("BrokerAcknowledgement", "NotRecorded", null, "No broker acknowledgement is retained.", [])
            : new("BrokerAcknowledgement", "InProgress", null,
                $"Submitted at {Time(sent.RecordedAt)}; no broker report is retained yet.", [sent.EventId]);
    }

    private static OrderTimelineStepDto FillsStep(
        JournalOrder order,
        IReadOnlyList<ExecutionJournalEntry> events,
        bool notSent,
        IReadOnlyList<ExecutionJournalEntry> reportFills,
        IReadOnlyList<ExecutionJournalEntry> activityFills)
    {
        if (notSent)
            return new("Fills", "NotApplicable", null, "Nothing was sent, so nothing can fill.", []);

        // The same executions can arrive as stream reports and as broker activity. Count one source,
        // preferring activity when it accounts for the whole filled quantity.
        var useActivity = activityFills.Count > 0
            && (reportFills.Count == 0 || activityFills.Sum(static entry => entry.ActivityFill!.Quantity) >= order.FilledQuantity);
        var fills = useActivity ? activityFills : reportFills;
        if (fills.Count == 0 && order.FilledQuantity <= 0m)
            return new("Fills", "NotRecorded", null, "No fill is retained.", []);

        var orderedKnown = events.Any(static entry => entry.Request is not null || entry.State is not null || entry.Report is not null);
        var average = order.AverageFillPrice is { } price ? $" at an average of {Exact(price)}" : string.Empty;
        var filled = orderedKnown
            ? $"{Exact(order.FilledQuantity)} of {Exact(order.Quantity)} filled{average}"
            : $"{Exact(order.FilledQuantity)} filled{average}";
        var status = !orderedKnown || order.FilledQuantity >= order.Quantity ? "Recorded" : "InProgress";
        if (fills.Count == 0)
        {
            var source = events.LastOrDefault(static entry => entry.State is { FilledQuantity: > 0m } || entry.Report is { FilledQuantity: > 0m });
            return new("Fills", status, source?.RecordedAt,
                $"{filled}, from the retained order status. The individual fills are not retained.", source is null ? [] : [source.EventId]);
        }

        var count = $"{fills.Count} {(useActivity ? "broker activity " : string.Empty)}{(useActivity ? "fill" : "report")}{(fills.Count == 1 ? string.Empty : "s")}";
        return new("Fills", status, fills[^1].RecordedAt,
            $"{filled} across {count}.{(orderedKnown ? string.Empty : " The ordered quantity is not retained.")}", Ids(fills));
    }

    private static string[] Ids(IReadOnlyList<ExecutionJournalEntry> entries) => entries.Select(static entry => entry.EventId).ToArray();

    private static List<string> Unresolved(IReadOnlyList<ExecutionJournalEntry> events, (string Uncertainty, string Detail)? recovery)
    {
        var unresolved = new List<string>();
        if (recovery is { } open && open.Uncertainty != "SubmissionOutcome")
            unresolved.Add(open.Detail);

        // An unconfirmed cancel or replace stays open until a broker report settles it. A refusal that
        // leaves the order pending cancellation settles nothing.
        AddUnconfirmed(events, "CancelIntent", "CancelOutcomeUnconfirmed",
            static report => report.ReportType is ExecutionReportType.CancelRejected && report.OrderStatus is not OrderStatus.PendingCancel,
            "A cancellation was requested and the broker has not confirmed it. The order may still fill.", unresolved);
        AddUnconfirmed(events, "ReplaceIntent", "ReplaceOutcomeUnconfirmed",
            static report => report.ReportType is ExecutionReportType.Modified or ExecutionReportType.ModificationRejected,
            "A replace was requested and the broker has not confirmed whether it took effect.", unresolved);
        if (events.LastOrDefault(static entry => entry.Report is not null)?.Report?.ReportType == ExecutionReportType.ModificationPending)
            unresolved.Add("The broker reported an amendment as pending; it may have reached the broker and needs reconciliation.");
        return unresolved.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The broker's report and the failed call are recorded independently, so the report can precede the
    /// unconfirmed marker. An answer to the command counts from the command's own intent. A report that
    /// the order is finished counts wherever it falls. A partial fill settles neither command.
    /// </summary>
    private static void AddUnconfirmed(IReadOnlyList<ExecutionJournalEntry> events, string intentKind, string markerKind,
        Func<ExecutionReport, bool> answers, string text, List<string> unresolved)
    {
        var ordered = events.ToList();
        var marker = ordered.FindLastIndex(entry => entry.Kind == markerKind);
        if (marker < 0)
            return;
        var intent = ordered.FindLastIndex(marker, entry => entry.Kind == intentKind);
        var from = intent >= 0 ? intent : marker;
        var settled = ordered.Skip(from).Any(entry => entry.Report is { } report && answers(report)) || HasTerminalReport(ordered);
        if (!settled)
            unresolved.Add(text);
    }

    private static bool HasTerminalReport(List<ExecutionJournalEntry> events)
    {
        // A confirmed replacement can follow its predecessor's cancellation or expiry, which then says
        // nothing about the order now working. A complete fill leaves nothing to work.
        var lastReplacement = events.FindLastIndex(static entry => entry.Report?.ReportType is ExecutionReportType.Modified);
        return events.Where((entry, index) => entry.Report is { } report && report.ReportType switch
        {
            ExecutionReportType.Modified or ExecutionReportType.ModificationPending => false,
            // A refused command's Rejected status describes the command, not the order.
            ExecutionReportType.CancelRejected or ExecutionReportType.ModificationRejected when report.OrderStatus is OrderStatus.Rejected => false,
            _ => OrderStatusFacts.IsTerminal(report.OrderStatus) && (report.OrderStatus is OrderStatus.Filled || index > lastReplacement)
        }).Any();
    }

    private static string Exact(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);

    private static string Time(DateTimeOffset value) => value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
}
