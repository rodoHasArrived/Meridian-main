namespace Meridian.Contracts.Workstation;

/// <summary>Stages of a decision-to-fill timeline, in causal order.</summary>
public static class StrategyDecisionTimelineStages
{
    /// <summary>The strategy's decision: its subject, outcome and the conditions behind it.</summary>
    public const string Signal = "signal";

    /// <summary>The order (and governed intent, where one was submitted) the decision placed.</summary>
    public const string Intent = "intent";

    /// <summary>Pre-trade risk verdicts retained in the execution audit trail.</summary>
    public const string Risk = "risk";

    /// <summary>Order lifecycle records: submission, broker acknowledgement and reports.</summary>
    public const string Broker = "broker";

    /// <summary>Fills of the order retained on the run.</summary>
    public const string Fill = "fill";

    /// <summary>Ledger postings of those fills, with their idempotency keys.</summary>
    public const string Posting = "posting";
}

/// <summary>How a timeline step was established.</summary>
public static class StrategyDecisionTimelineStepStatuses
{
    /// <summary>A retained record establishes the step.</summary>
    public const string Retained = "retained";

    /// <summary>
    /// The step applies to this decision but no retained record establishes it. This is not
    /// evidence that the step did not happen.
    /// </summary>
    public const string NotRetained = "not-retained";

    /// <summary>The step cannot exist for this decision (no order was placed; a backtest has no broker).</summary>
    public const string NotApplicable = "not-applicable";

    /// <summary>The source that would establish the step is not available to this read.</summary>
    public const string Unavailable = "unavailable";
}

/// <summary>One step of one decision's path from signal to posting.</summary>
/// <param name="Stage">One of <see cref="StrategyDecisionTimelineStages"/>.</param>
/// <param name="Status">One of <see cref="StrategyDecisionTimelineStepStatuses"/>.</param>
/// <param name="OccurredAt">The source time of the record, when it has one.</param>
/// <param name="Title">Short description of the step.</param>
/// <param name="Detail">Longer explanation, including why a step is not retained.</param>
/// <param name="Source">The read model the step came from.</param>
/// <param name="References">Identifiers that join the step to its records (order, fill, posting key).</param>
public sealed record StrategyDecisionTimelineStepDto(
    string Stage,
    string Status,
    DateTimeOffset? OccurredAt,
    string Title,
    string? Detail = null,
    string? Source = null,
    IReadOnlyDictionary<string, string>? References = null);

/// <summary>One rule evaluation or sizing step behind a decision.</summary>
public sealed record StrategyDecisionConditionDto(
    string RuleId,
    string ReasonCode,
    string Explanation,
    string Severity,
    IReadOnlyList<string> Evidence);

/// <summary>One decision and the retained path from it to its fills and postings.</summary>
/// <param name="SignalId">Identifier of the decision.</param>
/// <param name="SubjectId">What was decided about, usually a symbol.</param>
/// <param name="Outcome">The decision outcome, e.g. <c>Enter</c> or <c>Exit</c>.</param>
/// <param name="DecidedAt">Market time the decision was taken.</param>
/// <param name="IntendedQuantity">Signed quantity the decision asked for, when it could be sized.</param>
/// <param name="ReferencePrice">Price the decision and its sizing used.</param>
/// <param name="OrderId">The strategy order id the decision placed, if any.</param>
/// <param name="ClientOrderId">The OMS client order id for <paramref name="OrderId"/>, when an OMS was involved.</param>
/// <param name="IntentId">The governed intent id for <paramref name="OrderId"/>, when intents were submitted.</param>
/// <param name="Conditions">The conditions the decision recorded.</param>
/// <param name="Steps">The path from signal to posting, in stage order. Missing links are explicit steps.</param>
public sealed record StrategyDecisionTimelineItemDto(
    Guid SignalId,
    string SubjectId,
    string Outcome,
    DateTimeOffset DecidedAt,
    long? IntendedQuantity,
    decimal? ReferencePrice,
    Guid? OrderId,
    string? ClientOrderId,
    Guid? IntentId,
    IReadOnlyList<StrategyDecisionConditionDto> Conditions,
    IReadOnlyList<StrategyDecisionTimelineStepDto> Steps);

/// <summary>A page of a run's decision-to-fill timeline.</summary>
/// <param name="RunId">The run.</param>
/// <param name="Mode">The run mode.</param>
/// <param name="TraceRetained">False when the run retained no decision trace at all.</param>
/// <param name="TotalDecisions">Decisions retained for the run (or matching the signal filter).</param>
/// <param name="Offset">Index of the first decision on this page.</param>
/// <param name="Limit">Page size used.</param>
/// <param name="Decisions">This page of decisions, oldest first.</param>
/// <param name="Truncated">True when the run reached its trace retention cap.</param>
/// <param name="TruncationNote">Why later decisions are missing, when <paramref name="Truncated"/>.</param>
/// <param name="UnreadableLines">Retained trace lines that could not be read.</param>
/// <param name="CoverageNote">What the timeline can and cannot establish.</param>
public sealed record StrategyDecisionTimelineDto(
    string RunId,
    StrategyRunMode Mode,
    bool TraceRetained,
    int TotalDecisions,
    int Offset,
    int Limit,
    IReadOnlyList<StrategyDecisionTimelineItemDto> Decisions,
    bool Truncated,
    string? TruncationNote,
    int UnreadableLines,
    string CoverageNote);
