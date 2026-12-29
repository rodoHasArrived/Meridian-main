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
    /// A pairing of different identifiers that relied on an assumed identity says so in its explanation.
    /// Call this after matching: the matcher and its residuals need the shared label.
    /// </summary>
    public static StatementRunMatchResult Restore(StatementRunMatchResult result, string importId,
        IReadOnlyList<CanonicalStatementRow> rows, InternalReconciliationPopulations populations,
        IReadOnlyList<StatementSecurityResolution> resolutions)
    {
        // One journal can hold several securities, so a record is found by its own id, not its reference.
        var stated = rows.Select(row => (Id: $"{importId}:{row.SourceRowNumber}", Text: row.Symbol))
            .Concat(populations.Positions.Select(position => (Id: position.PositionId, Text: position.SecurityId)))
            .Concat(populations.LedgerTransactions.Select(transaction => (Id: transaction.TransactionId, Text: transaction.SecurityId)))
            .Where(item => !string.IsNullOrWhiteSpace(item.Text))
            .GroupBy(item => item.Id, StringComparer.Ordinal)
            .Where(group => group.Select(item => item.Text).Distinct(StringComparer.Ordinal).Count() == 1)
            .ToDictionary(group => group.Key, group => group.First().Text!, StringComparer.Ordinal);
        var assumed = resolutions.Where(static item => item.Status == StatementSecurityResolutionStatuses.AssumedFromCurrentRecord)
            .Select(static item => (item.Identifier, item.AsOf)).ToHashSet();
        return result with
        {
            Breaks = result.Breaks.Select(item => item with { MatchEvidence = AsStated(item.MatchEvidence) }).ToArray(),
            GroupAllocations = result.GroupAllocations.ToDictionary(pair => pair.Key, pair => AsStated(pair.Value), StringComparer.Ordinal)
        };

        RetainedStatementMatchEvidence AsStated(RetainedStatementMatchEvidence evidence)
        {
            var source = evidence.SourceAllocations.Select(One).ToArray();
            var ledger = evidence.LedgerAllocations.Select(One).ToArray();
            return evidence with
            {
                // First, because a skipped market value note is read back from the end of the explanation.
                Explanation = string.Concat(AssumedIn(source, ledger).Select(static identifier =>
                    $"Identity assumed: the Security Master records '{identifier}' for other dates only, so it was read as the only security recorded with it. "))
                    + evidence.Explanation,
                SourceAllocations = source,
                LedgerAllocations = ledger
            };
        }

        // The same text assumed on both sides would pair as text too, so it relied on no assumption.
        string[] AssumedIn(StatementMatchAllocation[] source, StatementMatchAllocation[] ledger)
        {
            var keys = source.Concat(ledger).Where(static row => row.RecordDate.HasValue)
                .Select(static row => StatementSecurityIdentity.Key(row.Instrument, row.RecordDate!.Value)).ToArray();
            if (source.Length == 0 || ledger.Length == 0
                || (keys.DistinctBy(static key => key.Identifier).Count() < 2 && keys.All(assumed.Contains)))
                return [];
            return keys.Where(assumed.Contains).Select(static key => key.Identifier).Distinct().Order(StringComparer.Ordinal).ToArray();
        }

        StatementMatchAllocation One(StatementMatchAllocation row)
            => row.Instrument is not null && stated.TryGetValue(row.RecordId, out var text) && text != row.Instrument
                ? row with { Instrument = text, ComparedAs = row.Instrument } : row;
    }
}
