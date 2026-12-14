namespace Meridian.Contracts.RuleEvaluation;

/// <summary>
/// What a strategy decided for one subject when its decision changed.
/// </summary>
public enum StrategyDecisionOutcome
{
    /// <summary>The subject stopped being a target: the strategy now wants no position in it.</summary>
    Exit = 0,

    /// <summary>The subject became a target: the strategy now wants a position in it.</summary>
    Enter = 1
}

/// <summary>
/// One recorded strategy decision: the subject, the outcome, the rule evaluations that produced
/// it, and the order (if any) it caused.
/// </summary>
/// <remarks>
/// Rows are written only when a subject's outcome changes, not on every evaluation, so a run's
/// trace stays proportional to its decisions rather than to its bars. <see cref="SignalId"/> is
/// the identifier downstream records (intent, order, fill, journal entry) can carry to link back
/// to the decision that caused them.
/// </remarks>
/// <param name="SignalId">Stable identifier for this decision.</param>
/// <param name="Input">The decision subject: symbol, subject type, and the strategy context.</param>
/// <param name="Decision">
/// The outcome, one <see cref="DecisionReason"/> per evaluated rule or sizing step, and the trace
/// envelope stamped with the market time the decision was taken.
/// </param>
/// <param name="IntendedQuantity">
/// Signed quantity the decision asked for at the time it was taken, or <c>null</c> when it could
/// not be sized (no price yet).
/// </param>
/// <param name="ReferencePrice">Price the decision and its sizing used.</param>
/// <param name="OrderId">The order this decision submitted, if one was submitted.</param>
public sealed record StrategyDecisionRecord(
    Guid SignalId,
    DecisionInput Input,
    DecisionResult<StrategyDecisionOutcome> Decision,
    long? IntendedQuantity = null,
    decimal? ReferencePrice = null,
    Guid? OrderId = null);
