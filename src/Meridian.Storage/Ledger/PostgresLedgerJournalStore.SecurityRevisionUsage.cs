using Meridian.Contracts.Tenancy;
using Npgsql;

namespace Meridian.Storage.Ledger;

/// <summary>A lot opening, relief or journal line from an atomic batch with both reference versions retained.</summary>
public sealed record LedgerSecurityRevisionUse(
    Guid MutationBatchId, string MutationKind, Guid LedgerBookId, string FundProfileId, string AccountingBasis, Guid PeriodId,
    Guid JournalEntryId, DateOnly EffectiveDate, Guid? TaxLotRecordId, Guid? JournalLegId);

/// <summary>Forward-only lookup. The caller must authorize each candidate ledger book in its current scope.</summary>
public interface ILedgerSecurityRevisionReader
{
    Task<IReadOnlyList<LedgerSecurityRevisionUse>> FindLotAndJournalUsesAsync(Guid securityId, long securityVersion,
        string tenantId, string companyId, Func<Guid, Task<string?>> resolveReadableFundAsync, int limit, CancellationToken ct = default);
}

public sealed partial class PostgresLedgerJournalStore : ILedgerSecurityRevisionReader
{
    public async Task<IReadOnlyList<LedgerSecurityRevisionUse>> FindLotAndJournalUsesAsync(Guid securityId, long securityVersion,
        string tenantId, string companyId, Func<Guid, Task<string?>> resolveReadableFundAsync, int limit, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(resolveReadableFundAsync);
        if (securityId == Guid.Empty || securityVersion < 1 || limit < 1)
            throw new ArgumentException("A security, a positive revision and a positive limit are required.");
        if (!TenantReadPredicate.IsResolvedTenant(tenantId) || !TenantReadPredicate.IsResolvedTenant(companyId)
            || !string.Equals(ResolveCallerTenant()?.Trim(), tenantId.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Ledger revision evidence requires an authenticated tenant and company.");

        // The batch carries the versions locked for the original write. Never substitute the
        // current security, lot or position version. Recheck ownership after book authorization.
        var scope = $"""
            from {Qualified("atomic_tax_lot_posting_batches")} a
            join {Qualified("ledger_books")} b on b.ledger_book_id = a.ledger_book_id
            join {Qualified("accounting_periods")} p on p.period_id = a.period_id and p.ledger_book_id = a.ledger_book_id
            join {Qualified("fund_profile_tenancy")} t on t.fund_profile_id = lower(trim(b.fund_profile_id))
            where a.security_id = @security and a.security_master_version = @version and a.book_position_version > 0
                and a.mutation_kind in ('Acquisition', 'Disposal')
                and lower(trim(t.tenant_id)) = lower(trim(@tenant)) and lower(trim(t.company_id)) = lower(trim(@company))
                and lower(trim(b.tenant_id)) = lower(trim(@tenant)) and lower(trim(p.tenant_id)) = lower(trim(@tenant))
            """;
        var candidates = new Dictionary<Guid, string>();
        await using (var connection = await OpenConnectionAsync(ct).ConfigureAwait(false))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"select distinct a.ledger_book_id, b.fund_profile_id {scope}";
            BindScope(command);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                candidates.Add(reader.GetGuid(0), reader.GetString(1));
        }

        var authorized = new Dictionary<Guid, string>();
        foreach (var (bookId, fund) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (await resolveReadableFundAsync(bookId).ConfigureAwait(false) == fund)
                authorized.Add(bookId, fund);
        }
        if (authorized.Count == 0)
            return [];

        // Independent rows avoid multiplying journal lines by the number of lots relieved.
        // A matching journal alone cannot establish a leg's instrument and position.
        await using var database = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var query = database.CreateCommand();
        query.CommandText = $"""
            with batches as (
                select a.*, b.fund_profile_id, b.accounting_basis
                {scope} and a.ledger_book_id = any(@books)
            )
            select a.mutation_batch_id, evidence.mutation_kind, a.ledger_book_id, a.fund_profile_id, a.accounting_basis,
                   a.period_id, j.journal_entry_id, {Qualified("journal_accounting_date")}(j.metadata, j.occurred_at),
                   evidence.lot_id, evidence.leg_id
            from batches a
            join {Qualified("journal_entries")} j on j.journal_entry_id = a.journal_entry_id and j.period_id = a.period_id
            cross join lateral (
                select m.tax_lot_record_id as lot_id, null::uuid as leg_id, m.mutation_kind
                from {Qualified("tax_lot_mutations")} m
                where m.mutation_batch_id = a.mutation_batch_id
                    and (m.mutation_kind = a.mutation_kind
                        or (a.mutation_kind = 'Disposal' and m.mutation_kind = 'BasisRedistribution'))
                    and m.journal_entry_id = a.journal_entry_id and m.source_event_id = a.source_event_id
                    and m.security_id = a.security_id and m.book_position_id = a.book_position_id
                union all
                select null::uuid, l.entry_id, a.mutation_kind
                from {Qualified("journal_legs")} l
                where l.journal_entry_id = a.journal_entry_id and l.period_id = a.period_id
                    and l.dimensions ->> 'instrumentId' = a.security_id::text
                    and l.dimensions ->> 'positionId' = a.book_position_id::text
            ) evidence
            order by j.global_sequence desc, a.mutation_batch_id, evidence.lot_id, evidence.leg_id
            limit @limit
            """;
        BindScope(query);
        query.Parameters.AddWithValue("books", authorized.Keys.ToArray());
        query.Parameters.AddWithValue("limit", limit);
        var uses = new List<LedgerSecurityRevisionUse>();
        await using var rows = await query.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await rows.ReadAsync(ct).ConfigureAwait(false))
        {
            var bookId = rows.GetGuid(2);
            if (!authorized.TryGetValue(bookId, out var fund) || fund != rows.GetString(3))
                throw new InvalidOperationException("The ledger book changed during the lookup.");
            uses.Add(new(rows.GetGuid(0), rows.GetString(1), bookId, fund, rows.GetString(4), rows.GetGuid(5),
                rows.GetGuid(6), rows.GetFieldValue<DateOnly>(7), rows.IsDBNull(8) ? null : rows.GetGuid(8),
                rows.IsDBNull(9) ? null : rows.GetGuid(9)));
        }
        return uses;

        void BindScope(NpgsqlCommand command)
        {
            command.Parameters.AddWithValue("security", securityId);
            command.Parameters.AddWithValue("version", securityVersion);
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("company", companyId);
        }
    }
}
