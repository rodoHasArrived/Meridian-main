using System.Globalization;
using Meridian.Contracts.RuleEvaluation;

namespace Meridian.Strategies.Services;

/// <summary>
/// A bounded, in-memory copy of the decisions an in-process strategy recorded, for a host that
/// returns a result but records no run (a batch sweep, a walk-forward window). A host with a run
/// id retains the trace in <see cref="IStrategyDecisionTraceStore"/> instead.
/// </summary>
/// <remarks>
/// The copy keeps the first <see cref="DefaultMaxDecisions"/> decisions, oldest first, and says
/// when it kept fewer than the strategy recorded: there is no silent cap. Reading the trace never
/// fails the run: a source that throws yields an empty, truncated snapshot naming the failure.
/// </remarks>
/// <param name="Decisions">The kept decisions, oldest first.</param>
/// <param name="RecordedDecisions">Decisions the strategy held when the snapshot was taken.</param>
/// <param name="IsTruncated">True when fewer decisions are kept than the strategy recorded.</param>
/// <param name="TruncationNote">Why decisions are missing, when <paramref name="IsTruncated"/>.</param>
public sealed record StrategyDecisionTraceSnapshot(
    IReadOnlyList<StrategyDecisionRecord> Decisions,
    int RecordedDecisions,
    bool IsTruncated,
    string? TruncationNote)
{
    /// <summary>Decisions kept on one result before the snapshot is marked truncated.</summary>
    public const int DefaultMaxDecisions = 1_000;

    /// <summary>
    /// Copies the decisions <paramref name="strategy"/> recorded. Null when the strategy does not
    /// implement <see cref="IStrategyDecisionTraceSource"/>, so it records no decisions at all.
    /// </summary>
    public static StrategyDecisionTraceSnapshot? Capture(object? strategy, int maxDecisions = DefaultMaxDecisions)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDecisions, 1);
        if (strategy is not IStrategyDecisionTraceSource source)
            return null;

        IReadOnlyList<StrategyDecisionRecord> recorded;
        try
        {
            recorded = source.DecisionTraces ?? [];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new StrategyDecisionTraceSnapshot([], 0, IsTruncated: true,
                $"The strategy's decision trace could not be read ({ex.GetType().Name}); no decisions are kept on this result.");
        }

        var count = recorded.Count;
        if (count <= maxDecisions)
            return new StrategyDecisionTraceSnapshot(recorded.ToArray(), count, IsTruncated: false, TruncationNote: null);

        return new StrategyDecisionTraceSnapshot(
            recorded.Take(maxDecisions).ToArray(),
            count,
            IsTruncated: true,
            string.Create(CultureInfo.InvariantCulture,
                $"Only the first {maxDecisions} of {count} recorded decisions are kept on this result."));
    }
}
