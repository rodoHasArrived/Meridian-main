using Meridian.Contracts.Reconciliation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Puts back the identifier each record stated. <see cref="StatementSecurityIdentity"/> compares both
/// sides under one label per security; retained evidence must say what the statement and the book said.
/// </summary>
internal static class StatementStatedIdentifiers
{
    /// <summary>
    /// Restores the instrument of every allocation and keeps the label it was compared under beside it.
    /// Call this after matching: the matcher and its residuals need the shared label.
    /// </summary>
    public static StatementRunMatchResult Restore(StatementRunMatchResult result, string importId,
        IReadOnlyList<CanonicalStatementRow> rows, InternalReconciliationPopulations populations)
    {
        // One journal can hold several securities, so a record is found by its own id, not its reference.
        var stated = rows.Select(row => (Id: $"{importId}:{row.SourceRowNumber}", Text: row.Symbol))
            .Concat(populations.Positions.Select(position => (Id: position.PositionId, Text: position.SecurityId)))
            .Concat(populations.LedgerTransactions.Select(transaction => (Id: transaction.TransactionId, Text: transaction.SecurityId)))
            .Where(item => !string.IsNullOrWhiteSpace(item.Text))
            .GroupBy(item => item.Id, StringComparer.Ordinal)
            .Where(group => group.Select(item => item.Text).Distinct(StringComparer.Ordinal).Count() == 1)
            .ToDictionary(group => group.Key, group => group.First().Text!, StringComparer.Ordinal);
        return result with
        {
            Breaks = result.Breaks.Select(item => item with { MatchEvidence = AsStated(item.MatchEvidence) }).ToArray(),
            GroupAllocations = result.GroupAllocations.ToDictionary(pair => pair.Key, pair => AsStated(pair.Value), StringComparer.Ordinal)
        };

        RetainedStatementMatchEvidence AsStated(RetainedStatementMatchEvidence evidence) => evidence with
        {
            SourceAllocations = evidence.SourceAllocations.Select(One).ToArray(),
            LedgerAllocations = evidence.LedgerAllocations.Select(One).ToArray()
        };

        StatementMatchAllocation One(StatementMatchAllocation row)
            => row.Instrument is not null && stated.TryGetValue(row.RecordId, out var text) && text != row.Instrument
                ? row with { Instrument = text, ComparedAs = row.Instrument } : row;
    }
}
