using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.FinancialOperations.Reconciliation;

public sealed record FinancialImportRowView(string SegmentId, int Number, string Outcome, string? EconomicId,
    string? RevisionId, string? PriorRevision, string? Reverses, StatementCanonicalRecord Record);

public sealed record FinancialImportRowPage(int Offset, int Total, FinancialImportRowView[] Rows);

public sealed partial class FinancialImportBatchService
{
    public async Task<FinancialImportBatch[]> ListAsync(FinancialImportSubject subject, CancellationToken ct = default)
    {
        var owner = await AuthorizeAsync(subject, ct, retained: true).ConfigureAwait(false);
        var journal = await ReadAsync(store, owner.AccountKey, ct).ConfigureAwait(false);
        var closed = await intake.IsPeriodClosedAsync(owner.Authorization(), ct).ConfigureAwait(false);
        var result = journal.Batches.Where(b => b.Subject.SameSource(owner))
            .OrderByDescending(b => b.History[0].At)
            .Select(b => closed ? b with { IsReadOnly = true } : b).ToArray();
        if (closed && result.Length == 0)
            throw new InvalidOperationException("This closed period has no retained batches.");
        return result;
    }

    /// <summary>Read a page in source order, including omitted rows and the reason each was omitted.</summary>
    public async Task<FinancialImportRowPage> RowsAsync(FinancialImportSubject subject, Guid id, long version,
        int offset, int limit, CancellationToken ct = default)
    {
        if (offset < 0 || limit is < 1 or > 100)
            throw new ArgumentException("Select a nonnegative offset and between 1 and 100 rows.");
        var (_, batch) = await LoadAsync(subject, id, version, ct, retained: true).ConfigureAwait(false);
        var segments = await ReadSegmentsAsync(store, batch, ct).ConfigureAwait(false);
        var population = batch.Assessment == null ? null : await ReadSelectionAsync(store, batch, ct).ConfigureAwait(false);
        var active = population?.Rows.ToDictionary(r => (r.SegmentId, r.Number)) ?? [];
        var omitted = population?.Exclusions.ToDictionary(r => (r.SegmentId, r.Number)) ?? [];
        var page = new List<FinancialImportRowView>();
        var total = 0;
        foreach (var (segment, evidence) in segments)
        {
            for (var index = 0; index < segment.Records; index++, total++)
            {
                if (total < offset || page.Count >= limit)
                    continue;
                var number = evidence.SourceRows[index];
                var key = (segment.Id, number);
                var selected = active.GetValueOrDefault(key);
                var excluded = omitted.GetValueOrDefault(key);
                var outcome = selected != null ? "Included" : excluded?.Reason ?? "Staged";
                page.Add(new(segment.Id, number, outcome, selected?.EconomicId ?? excluded?.MatchedId,
                    selected?.RevisionId, selected?.PriorRevision, selected?.Reverses, evidence.Parse.Records[index]));
            }
        }
        return new(offset, total, page.ToArray());
    }
}
