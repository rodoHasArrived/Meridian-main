using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// One active economic event in an accepted statement batch. Replacements retain the
/// economic identity and change the revision. Multiple source rows can evidence one event.
/// </summary>
public sealed record AcceptedFinancialTransaction(
    string EconomicId,
    string RevisionId,
    string RunId,
    string Institution,
    Guid BatchId,
    StatementCanonicalRecord Record)
{
    // Derived only from the verified selection. The immutable classification journal
    // stores the original batch reference, never a caller-supplied supersession list.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> ReconciledImports { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlySet<Guid>? IdenticalPredecessors { get; init; }
}

/// <summary>
/// Reads the current accepted activities for the exact financial subject. Staged rows,
/// repeated evidence, snapshots and superseded versions do not contribute activity.
/// </summary>
public interface IAcceptedFinancialPopulationReader
{
    Task<IReadOnlyList<AcceptedFinancialTransaction>> ReadAcceptedAsync(
        string tenantId,
        string companyId,
        CloseReadinessScopeDto scope,
        CancellationToken ct = default);
}
