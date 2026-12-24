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
public sealed record StrategyDecisionData(string? Source, long? Sequence, string ContentSha256);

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
