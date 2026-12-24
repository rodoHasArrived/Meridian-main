using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;

namespace Meridian.Execution.Sdk;

/// <summary>What made a strategy run call its strategy.</summary>
public static class StrategyDecisionTriggers
{
    public const string Start = "start";
    public const string Trade = "trade";
    public const string Quote = "quote";
    public const string Bar = "bar";
    public const string OrderBook = "order-book";
    public const string OrderFill = "order-fill";
    public const string OrderTerminated = "order-terminated";
    public const string DayEnd = "day-end";
}

/// <summary>
/// The exact market observation a strategy was handling. If the stored copy of that observation
/// hashes to another value, what is stored now is not what the strategy saw.
/// </summary>
/// <param name="Source">The provider that supplied it; null when it did not say.</param>
/// <param name="Sequence">The provider sequence number; null when there is none.</param>
/// <param name="ContentSha256">
/// SHA-256 of the observation's payload as JSON, without the canonical trade conditions storage adds.
/// </param>
public sealed record StrategyDecisionData(string? Source, long? Sequence, string ContentSha256)
{
    /// <summary>
    /// What the host's provider comparison said about this source's price when the order was placed.
    /// Null when the host does not compare providers, or on an order retained before this was recorded.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StrategyDecisionAgreement? Agreement { get; init; }
}

/// <summary>Whether another provider disputed the price a strategy was acting on.</summary>
public static class StrategyDecisionAgreementStatuses
{
    /// <summary>At least one other provider differed by more than the tolerance.</summary>
    public const string Disputed = "disputed";

    /// <summary>Every provider compared was within the tolerance. This does not prove the price is right.</summary>
    public const string WithinTolerance = "within-tolerance";

    /// <summary>No other provider was compared at that time, so nothing is known either way.</summary>
    public const string NotCompared = "not-compared";
}

/// <summary>
/// The latest provider comparison known when an order was placed. Comparison runs beside the feed,
/// so it can be a moment older than the observation itself. It never prices, sizes, routes or
/// admits an order.
/// </summary>
/// <param name="Status">One of <see cref="StrategyDecisionAgreementStatuses"/>.</param>
/// <param name="ComparedAt">Event time of the comparison; null when there was none.</param>
public sealed record StrategyDecisionAgreement(string Status, DateTimeOffset? ComparedAt = null)
{
    /// <summary>The largest difference; null unless the price was disputed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StrategyDecisionDispute? Dispute { get; init; }
}

/// <summary>The largest difference above tolerance between the decision's source and another provider.</summary>
/// <param name="Field">Price, BidPrice or AskPrice.</param>
/// <param name="SourceValue">What the decision's source reported.</param>
/// <param name="OtherProvider">The provider that differed.</param>
/// <param name="OtherValue">What it reported.</param>
/// <param name="DifferencePercent">Absolute difference over the larger value, in percent.</param>
/// <param name="TolerancePercent">The tolerance in force.</param>
public sealed record StrategyDecisionDispute(
    string Field, string SourceValue, string OtherProvider, string OtherValue, decimal? DifferencePercent, double? TolerancePercent);

/// <summary>
/// One call of a strategy that placed at least one order. Every order placed in that call carries
/// the same decision. Only a strategy run records it; it never prices, sizes, routes or admits an
/// order. An order without one is unattributed: an operator ticket, an order the strategy placed
/// outside a call the run made, or an order retained before this record existed.
/// </summary>
/// <param name="DecisionId">Derived from the run, activation and sequence by <see cref="Create"/>.</param>
/// <param name="RunId">The strategy run.</param>
/// <param name="ActivationId">
/// One start of the run in one process. A restarted run keeps its run id and counts from one
/// again, so run and sequence alone would give two decisions the same id.
/// </param>
/// <param name="Sequence">The call's position within the activation, starting at one.</param>
/// <param name="Trigger">One of <see cref="StrategyDecisionTriggers"/>.</param>
/// <param name="TriggeredAt">The market event's or fill's own time; otherwise the run's clock.</param>
public sealed record StrategyDecision(
    string DecisionId, string RunId, Guid ActivationId, long Sequence, string Trigger, DateTimeOffset TriggeredAt)
{
    /// <summary>The symbol of the market event or fill; it can differ from the order's own.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TriggerSymbol { get; init; }

    /// <summary>The market observation being handled; null when the call was not for a market event.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StrategyDecisionData? Data { get; init; }

    public static StrategyDecision Create(
        string runId, Guid activationId, long sequence, string trigger, DateTimeOffset triggeredAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sequence);
        return new("sd1-" + Sha256Digest.ComputeUtf8($"{runId}\n{activationId:N}\n{sequence}"),
            runId, activationId, sequence, trigger, triggeredAt);
    }
}
