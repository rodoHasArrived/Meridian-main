using Meridian.Contracts.Integrations;
using Npgsql;

namespace Meridian.Storage.FundAccounts;

public partial interface IFinancialSyncStore
{
    Task<IReadOnlyList<FinancialTransactionRevision>> CurrentAsync(FinancialSyncScope scope, CancellationToken ct);
}

public sealed partial class PostgresFundAccountStore
{
    public async Task<IReadOnlyList<FinancialTransactionRevision>> CurrentAsync(FinancialSyncScope scope, CancellationToken ct)
    {
        RequireFinancialScope(scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = SyncCommand(db, null, scope, $"""
            SELECT r.evidence::text FROM {Qualified("financial_transaction_revision")} r
            JOIN {Qualified("financial_transaction_current")} c USING(source_key,revision)
            WHERE r.scope_key=@scope ORDER BY r.source_key
            """);
        var result = new List<FinancialTransactionRevision>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            result.Add(Decode<FinancialTransactionRevision>(reader.GetString(0)));
        return result;
    }

    // The immutable version and the current pointer move in the same transaction as the bank feed projection.
    private async Task AppendRevisionsAsync(NpgsqlConnection db, NpgsqlTransaction tx, FinancialSyncScope scope,
        Guid? runId, IReadOnlyList<FinancialTransactionRevision> revisions, CancellationToken ct)
    {
        if (revisions.Count == 0)
            return;
        foreach (var revision in revisions)
        {
            if (scope.SourceKey(revision.Observation.ExternalAccountId, revision.Observation.TransactionId) != revision.SourceKey)
                throw new InvalidDataException("Financial source identity changed.");
        }
        await using var cmd = SyncCommand(db, tx, scope, $"""
            INSERT INTO {Qualified("financial_source_transaction")}
              (scope_key,source_key,external_account_id,transaction_id,account_id,line_id)
              SELECT DISTINCT @scope, r->>'sourceKey', r->'observation'->>'externalAccountId', r->'observation'->>'transactionId',
                     (r->>'accountId')::uuid, (r->>'lineId')::uuid
              FROM jsonb_array_elements(@rows::jsonb) r
              ON CONFLICT (source_key) DO NOTHING;
            WITH incoming AS (
              SELECT r, r->>'sourceKey' AS source_key, (r->>'revision')::int AS rev
              FROM jsonb_array_elements(@rows::jsonb) r
            ), sequenced AS (
              SELECT i.*, COALESCE(c.revision,0)+row_number() OVER (PARTITION BY i.source_key ORDER BY i.rev) AS expected
              FROM incoming i
              LEFT JOIN {Qualified("financial_transaction_current")} c USING(source_key)
            ), appended AS (
              INSERT INTO {Qualified("financial_transaction_revision")}(scope_key,source_key,revision,run_id,evidence)
                SELECT @scope,i.source_key,i.rev,@run::uuid,i.r
                FROM sequenced i JOIN {Qualified("financial_source_transaction")} s USING(source_key)
                WHERE s.scope_key=@scope AND s.account_id=(i.r->>'accountId')::uuid AND s.line_id=(i.r->>'lineId')::uuid
                  AND i.rev=i.expected RETURNING source_key,revision
            ), advanced AS (
              INSERT INTO {Qualified("financial_transaction_current")}(source_key,revision)
                SELECT source_key,max(revision) FROM appended GROUP BY source_key
                ON CONFLICT(source_key) DO UPDATE SET revision=EXCLUDED.revision
            )
            SELECT count(*) FROM appended
            """, ("rows", Evidence(revisions)), ("run", runId));
        if ((long)(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))! != revisions.Count)
            throw new InvalidOperationException("Financial revision history or account binding changed.");
    }
}
