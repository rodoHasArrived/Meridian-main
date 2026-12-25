using Meridian.Contracts.RuleEvaluation;

namespace Meridian.Strategies.Interfaces;

/// <summary>Kinds of line a run's decision-trace history holds.</summary>
public static class StoredStrategyDecisionTraceKinds
{
    /// <summary>One version of a decision record. A later version of the same signal supersedes it.</summary>
    public const string Decision = "decision";

    /// <summary>
    /// The run reached a retention cap (decision lines or bytes), or its host stopped capturing.
    /// Nothing recorded after this line is retained, and the marker says so rather than letting
    /// the history look complete.
    /// </summary>
    public const string Truncated = "truncated";
}

/// <summary>
/// One retained line of a run's decision trace: a version of a <see cref="StrategyDecisionRecord"/>
/// with the order identities the host used for it, or the run's truncation marker.
/// </summary>
/// <param name="Kind">One of <see cref="StoredStrategyDecisionTraceKinds"/>.</param>
/// <param name="RunId">The run the line belongs to.</param>
/// <param name="Sequence">Position of the line in the run's history, from 1, across activations.</param>
/// <param name="CapturedAt">When the host retained the line (not when the decision was taken).</param>
/// <param name="Decision">The decision record version; null on a truncation marker.</param>
/// <param name="ClientOrderId">
/// The OMS client order id the host submitted for <see cref="StrategyDecisionRecord.OrderId"/>, when
/// an OMS was involved. Null for a backtest, whose orders never leave the simulator.
/// </param>
/// <param name="IntentId">
/// The governed order intent id for <see cref="StrategyDecisionRecord.OrderId"/>, when the run
/// submitted intents (a paper run with its own session). Null otherwise.
/// </param>
/// <param name="Cap">On a truncation marker, the number of decision lines retained before it.</param>
/// <param name="Note">On a truncation marker, why later lines are missing.</param>
public sealed record StoredStrategyDecisionTrace(
    string Kind,
    string RunId,
    long Sequence,
    DateTimeOffset CapturedAt,
    StrategyDecisionRecord? Decision = null,
    string? ClientOrderId = null,
    Guid? IntentId = null,
    int? Cap = null,
    string? Note = null);

/// <summary>A run's retained decision trace, read back.</summary>
/// <param name="Decisions">
/// The latest retained version of each decision, in the order the decisions were first retained.
/// </param>
/// <param name="Truncation">The truncation marker, when the run reached its cap; otherwise null.</param>
/// <param name="RetainedLines">Readable lines in the history, decision versions and marker included.</param>
/// <param name="UnreadableLines">
/// Lines that could not be read, such as a line torn by a crash mid-write. Counted, never repaired.
/// </param>
/// <param name="RetainedBytes">
/// Bytes the history occupies, readable and unreadable lines included, so a later activation
/// continues the run's byte cap where the earlier one stopped.
/// </param>
public sealed record StrategyDecisionTraceLoad(
    IReadOnlyList<StoredStrategyDecisionTrace> Decisions,
    StoredStrategyDecisionTrace? Truncation,
    int RetainedLines,
    int UnreadableLines,
    long RetainedBytes = 0)
{
    /// <summary>No history retained for the run.</summary>
    public static StrategyDecisionTraceLoad Empty { get; } = new([], null, 0, 0);

    /// <summary>True when the run reached its cap and later decisions were not retained.</summary>
    public bool IsTruncated => Truncation is not null;
}

/// <summary>
/// Append-only, run-scoped history of the decision records a strategy implementing
/// <see cref="Meridian.Backtesting.Sdk.IStrategyDecisionTraceSource"/> produced. Each append is
/// flushed to disk before it returns, so a host that crashes keeps every decision retained before
/// the crash. Lines are never rewritten; a decision that changes later (its order was linked, a
/// reason was added) is appended again and the latest line wins on read.
/// </summary>
public interface IStrategyDecisionTraceStore
{
    /// <summary>Durably appends <paramref name="lines"/> to the history of <paramref name="runId"/>.</summary>
    Task AppendAsync(string runId, IReadOnlyList<StoredStrategyDecisionTrace> lines, CancellationToken ct = default);

    /// <summary>Reads the history of <paramref name="runId"/>; an absent history is empty.</summary>
    Task<StrategyDecisionTraceLoad> LoadAsync(string runId, CancellationToken ct = default);
}
