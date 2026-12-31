using Meridian.Contracts.Tenancy;

namespace Meridian.Storage.Ledger;

/// <summary>Identity only. Never exposes lots, grants, other books or unbound periods.</summary>
public sealed record FillJournalReceipt(Guid BatchId, Guid JournalId, string Fingerprint, Guid[] Components)
{
    /// <summary>Compare two bounded observations by identity, not by array order or reference.</summary>
    public static bool SameEvidence(IReadOnlyCollection<FillJournalReceipt> before, IReadOnlyCollection<FillJournalReceipt> after)
    {
        if (before.Count != after.Count)
            return false;
        var indexed = new Dictionary<Guid, FillJournalReceipt>();
        foreach (var receipt in before)
            if (!indexed.TryAdd(receipt.BatchId, receipt))
                return false;
        foreach (var receipt in after)
        {
            if (!indexed.Remove(receipt.BatchId, out var prior) || prior.JournalId != receipt.JournalId
                || !string.Equals(prior.Fingerprint, receipt.Fingerprint, StringComparison.Ordinal)
                || prior.Components.Length != receipt.Components.Length)
                return false;
            var components = prior.Components.ToHashSet();
            if (components.Count != prior.Components.Length || !receipt.Components.All(components.Remove) || components.Count != 0)
                return false;
        }
        return indexed.Count == 0;
    }
}

public sealed partial class PostgresLedgerJournalStore
{
    /// <summary>
    /// Confirm atomic trades and the complete set of original components in a single statement.
    /// A corrected family requires separate investigation. Never enter the posting recovery path.
    /// </summary>
    public async Task<IReadOnlyList<FillJournalReceipt>> ReadUncorrectedFillReceiptsAsync(
        string tenant, Guid book, Guid period, IReadOnlyCollection<Guid> batches, CancellationToken ct)
    {
        if (book == Guid.Empty || period == Guid.Empty || batches.Count is < 1 or > 50
            || !TenantReadPredicate.IsResolvedTenant(tenant) || ResolveCallerTenant() != tenant)
            return [];

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $$"""
            with authorized as (
                select p.period_id from {{Qualified("accounting_periods")}} p
                where p.ledger_book_id = @book and p.tenant_id = @tenant
            ), trades as (
                select b.mutation_batch_id, b.journal_entry_id, b.canonical_fingerprint,
                       j.metadata ->> 'fillId' as fill_id
                from {{Qualified("atomic_tax_lot_posting_batches")}} b
                join authorized a on a.period_id = b.period_id
                join {{Qualified("journal_entries")}} j on j.journal_entry_id = b.journal_entry_id
                    and j.period_id = b.period_id
                where b.ledger_book_id = @book and b.period_id = @period
                    and b.mutation_batch_id = any(@batches)
            ), components as (
                select t.mutation_batch_id, j.journal_entry_id, j.period_id
                from trades t join {{Qualified("journal_entries")}} j on j.metadata ->> 'fillId' = t.fill_id
                join authorized a on a.period_id = j.period_id
                limit 1001
            ), links as (
                select j.source_journal_entry_id as predecessor,
                    regexp_replace(lower(j.metadata -> 'tags' ->> 'reversal.of'), '[[:space:](){}-]', '', 'g') as target,
                    regexp_replace(lower(j.metadata -> 'tags' ->> 'reversalOfJournalEntryId'), '[[:space:](){}-]', '', 'g') as legacy
                from {{Qualified("journal_entries")}} j
                join authorized a on a.period_id = j.period_id
                where j.source_journal_entry_id is not null
                    or j.metadata -> 'tags' ->> 'reversal.of' is not null
                    or j.metadata -> 'tags' ->> 'reversalOfJournalEntryId' is not null
            ), changed as (
                select distinct c.mutation_batch_id
                from links l join components c on l.predecessor = c.journal_entry_id
                    or replace(c.journal_entry_id::text, '-', '') in (l.target, l.legacy)
                    or l.target like '%x%' or l.legacy like '%x%'
                union
                select b.corrects_mutation_batch_id from {{Qualified("atomic_tax_lot_posting_batches")}} b
                join authorized a on a.period_id = b.period_id
                where b.ledger_book_id = @book and b.corrects_mutation_batch_id = any(@batches)
            )
            select t.mutation_batch_id, t.journal_entry_id, t.canonical_fingerprint, array_agg(c.journal_entry_id)
            from trades t join components c using (mutation_batch_id)
            where (select count(*) from components) <= 1000
                and not exists (select 1 from changed x where x.mutation_batch_id = t.mutation_batch_id)
            group by t.mutation_batch_id, t.journal_entry_id, t.canonical_fingerprint
            having bool_and(c.period_id = @period)
            """;
        command.Parameters.AddWithValue("book", book);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("period", period);
        command.Parameters.AddWithValue("batches", batches.ToArray());
        command.CommandTimeout = 2;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        List<FillJournalReceipt> result = [];
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            result.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetFieldValue<Guid[]>(3)));
        return result;
    }
}
