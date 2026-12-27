using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;

namespace Meridian.Backtesting.Interop;

/// <summary>
/// Links a <see cref="CrossEngineReconciliation"/> to the strategy run it was made for, so the
/// promotion review can show whether the run's behaviour reproduces in another engine. Evidence
/// only: retaining a record changes no gate.
/// </summary>
public static class CrossEngineReproductionRecords
{
    /// <summary>
    /// The record for <paramref name="reconciliation"/> of run <paramref name="runId"/>. The
    /// reconciliation's right-hand engine is the one compared; its left is the baseline. Differences
    /// no declared assumption explains come first, and at most
    /// <see cref="StrategyRunCrossEngineReproduction.MaxRetainedDifferences"/> are kept. The
    /// tolerances are the ones the reconciliation itself was made with, never a caller's claim.
    /// </summary>
    public static StrategyRunCrossEngineReproduction Create(
        string runId,
        CrossEngineReconciliation reconciliation,
        DateTimeOffset recordedAt,
        EngineScenario? scenario = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(reconciliation);
        if (reconciliation.PriceTolerance < 0m || reconciliation.CashTolerance < 0m)
            throw new ArgumentOutOfRangeException(nameof(reconciliation), "Tolerances cannot be negative.");

        var differences = reconciliation.Discrepancies
            .OrderBy(static d => d.Category == EngineDiscrepancyCategory.AssumptionMismatch || d.AttributedTo is not null ? 1 : 0)
            .Select(static d => new CrossEngineNamedDifference(d.Category.ToString(), d.Subject, d.Left, d.Right, d.AttributedTo))
            .Take(StrategyRunCrossEngineReproduction.MaxRetainedDifferences)
            .ToArray();

        return new StrategyRunCrossEngineReproduction(
            RecordId: $"xer-{Guid.NewGuid():N}",
            RunId: runId.Trim(),
            BaselineEngine: reconciliation.Left.ToString(),
            ComparedEngine: reconciliation.Right.ToString(),
            ComparedEngineName: EngineName(reconciliation.Right),
            RecordedAt: recordedAt,
            BothCompleted: reconciliation.BothCompleted,
            AssumptionsComparable: reconciliation.AssumptionsComparable,
            Agrees: reconciliation.Agrees,
            PriceTolerance: reconciliation.PriceTolerance,
            CashTolerance: reconciliation.CashTolerance,
            DifferenceCount: reconciliation.Discrepancies.Count,
            Differences: differences,
            ScenarioId: scenario?.ScenarioId,
            ScenarioHash: scenario?.ContentHash(),
            SyntheticScenario: scenario?.IsSynthetic);
    }

    /// <summary>Builds the record for <paramref name="reconciliation"/> and appends it to <paramref name="store"/>.</summary>
    public static async Task<StrategyRunCrossEngineReproduction> RetainAsync(
        ICrossEngineReproductionStore store,
        string runId,
        CrossEngineReconciliation reconciliation,
        TimeProvider clock,
        EngineScenario? scenario = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(clock);
        var record = Create(runId, reconciliation, clock.GetUtcNow(), scenario);
        await store.AppendAsync(record, ct).ConfigureAwait(false);
        return record;
    }

    // The catalog's operator-facing name for a known component; its id otherwise.
    private static string EngineName(EngineIdentity engine) =>
        ExternalComponentCatalog.All.Append(ExternalComponentCatalog.MeridianNative).FirstOrDefault(component =>
            string.Equals(component.Id, engine.ComponentId, StringComparison.Ordinal))?.DisplayName
        ?? engine.ComponentId;
}
