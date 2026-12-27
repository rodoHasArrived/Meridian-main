namespace Meridian.Strategies.Models;

/// <summary>
/// One difference a cross-engine reconciliation found, as retained with a strategy run. The
/// category and subject are the reconciler's own words (for example <c>FillPrice</c> and
/// <c>order at bar 2 (sell)</c>).
/// </summary>
/// <param name="Category">The reconciler's discrepancy category.</param>
/// <param name="Subject">What differed.</param>
/// <param name="Left">The baseline engine's value, when it has one.</param>
/// <param name="Right">The compared engine's value, when it has one.</param>
/// <param name="AttributedTo">The declared assumption difference that explains it; null when none does.</param>
public sealed record CrossEngineNamedDifference(
    string Category,
    string Subject,
    string? Left,
    string? Right,
    string? AttributedTo);

/// <summary>
/// A retained reconciliation of a strategy run's behaviour against another engine (for example
/// Meridian's native engine against NautilusTrader or LEAN), linked to the run by
/// <see cref="RunId"/>. Evidence only: the promotion review shows it and no gate, approval or
/// order admission reads it. A record is appended once and never rewritten.
/// </summary>
/// <param name="RecordId">Identifier of this record.</param>
/// <param name="RunId">The strategy run the reconciliation was made for.</param>
/// <param name="BaselineEngine">The engine treated as the baseline, as its identity reads (component and version).</param>
/// <param name="ComparedEngine">The engine compared against it, as its identity reads.</param>
/// <param name="ComparedEngineName">Operator-facing name of the compared engine.</param>
/// <param name="RecordedAt">When the reconciliation was retained.</param>
/// <param name="BothCompleted">Both engines' runs completed.</param>
/// <param name="AssumptionsComparable">The engines declared the same effective assumptions.</param>
/// <param name="Agrees">Both completed under the same assumptions and the numbers matched within tolerance.</param>
/// <param name="PriceTolerance">Largest per-unit price difference treated as equal.</param>
/// <param name="CashTolerance">Largest fee or cash difference treated as equal.</param>
/// <param name="DifferenceCount">Every difference found, including any not retained in <see cref="Differences"/>.</param>
/// <param name="Differences">The differences, unexplained ones first; at most <see cref="MaxRetainedDifferences"/>.</param>
/// <param name="ScenarioId">The engine scenario the run was reconciled on, when one was used.</param>
/// <param name="ScenarioHash">Content hash of that scenario.</param>
/// <param name="SyntheticScenario">True when the scenario's bars were generated rather than observed.</param>
public sealed record StrategyRunCrossEngineReproduction(
    string RecordId,
    string RunId,
    string BaselineEngine,
    string ComparedEngine,
    string ComparedEngineName,
    DateTimeOffset RecordedAt,
    bool BothCompleted,
    bool AssumptionsComparable,
    bool Agrees,
    decimal PriceTolerance,
    decimal CashTolerance,
    int DifferenceCount,
    IReadOnlyList<CrossEngineNamedDifference> Differences,
    string? ScenarioId = null,
    string? ScenarioHash = null,
    bool? SyntheticScenario = null)
{
    /// <summary>Most differences one record retains; <see cref="DifferenceCount"/> still counts them all.</summary>
    public const int MaxRetainedDifferences = 50;
}

/// <summary>Every readable reproduction record, and how many retained lines could not be read.</summary>
public sealed record CrossEngineReproductionLoad(
    IReadOnlyList<StrategyRunCrossEngineReproduction> Records,
    int UnreadableLines);
