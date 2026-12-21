using Meridian.Contracts.Integrations;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>Optional host authority invoked after source and review checks but before reconciliation starts.</summary>
public interface IStatementPublicationSink
{
    Task<StatementPublicationRun?> RetainAsync(StatementImportCommitRequest request,
        StatementParseResult source, IReadOnlyDictionary<int, string> excluded, IReadOnlyCollection<int> quarantined,
        CancellationToken ct);
}
