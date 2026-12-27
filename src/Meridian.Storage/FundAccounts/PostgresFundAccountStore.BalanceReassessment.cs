using System.Globalization;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Npgsql;

namespace Meridian.Storage.FundAccounts;

public partial interface IFinancialSyncStore
{
    Task<int> ReassessBalancesAsync(FinancialMonitorScope access, string actor, CancellationToken ct);
}

public sealed partial class PostgresFundAccountStore
{
    private sealed record BalanceSource(long Checkpoint, Guid Receipt, StatementAccountScope Binding, string Stamp,
        DateOnly? ExcludedThrough, bool Current, Guid[] AssessmentIds);

    // Same account locks as the statement and feed writers. Always re-read after waiting.
    public async Task<int> ReassessBalancesAsync(FinancialMonitorScope access, string actor, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var scope = access.Scope;
        RequireFinancialScope(scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        // Publication and BeginAsync lock checkpoint, mapping, then account. Acquire the
        // foreign key lock up front so a publisher cannot wait on us while we wait on it.
        await using var checkpoint = SyncCommand(db, tx, scope, $"""
            SELECT version FROM {Qualified("financial_sync_checkpoint")}
            WHERE scope_key=@scope AND tenant_id=@tenant AND company_id=@company FOR KEY SHARE
            """, ("tenant", scope.TenantId), ("company", scope.CompanyId));
        if (await checkpoint.ExecuteScalarAsync(ct).ConfigureAwait(false) is not long version || version < 1)
            return 0;
        await CheckFinancialAccessAsync(db, tx, access, ct).ConfigureAwait(false);
        // Avoid contending with ingestion or recovery on an idle poll. Never trust the first
        // read for a write. A newer input could have committed while we waited for the locks.
        var needsWork = false;
        foreach (var account in access.Accounts)
            if (await ReadBalanceSourceAsync(db, tx, scope, account, ct).ConfigureAwait(false) is { Current: false })
            {
                needsWork = true;
                break;
            }
        if (!needsWork)
            return 0;

        await LockMappedAccountsAsync(db, tx, access, ct).ConfigureAwait(false);
        var inserted = 0;
        foreach (var account in access.Accounts)
        {
            var source = await ReadBalanceSourceAsync(db, tx, scope, account, ct).ConfigureAwait(false);
            if (source is null || source.Current)
                continue;
            var closes = await ReadStatementClosesAsync(db, tx, source.Binding, null, ct).ConfigureAwait(false);
            var revisions = await ReadBalanceRevisionsAsync(db, tx, scope, account, ct).ConfigureAwait(false);
            var prior = await ReadAssessmentSetAsync(db, tx, scope, account, source.AssessmentIds, ct).ConfigureAwait(false);
            var priorByClose = prior.ToDictionary(a => a.Control.Through ?? DateOnly.MinValue);
            var invalid = revisions.Any(r => r.Current && r.Row.Observation.IsPosted &&
                (r.Row.Observation.BookingDate is null || r.Row.Observation.Currency != account.Currency ||
                 r.Row.Observation.ProviderAmount is null));
            var byClose = PartitionByClose(closes, revisions);
            var ids = new List<Guid>();
            // A partial pair still gives the operator a precise explanation. Never jump over a
            // conflicting or incomplete close in order to manufacture a longer comparison.
            var windows = Math.Max(1, closes.Count - 1);
            for (var index = 0; index < windows; index++)
            {
                ct.ThrowIfCancellationRequested();
                var closing = closes.ElementAtOrDefault(index);
                var opening = closes.ElementAtOrDefault(index + 1);
                var key = closing?.Date ?? DateOnly.MinValue;
                var previous = priorByClose.GetValueOrDefault(key);
                var assessment = CompareWindow(account, source, opening, closing,
                    byClose.GetValueOrDefault(key) ?? [], previous, invalid);
                if (previous?.EvidenceDigest == assessment.Summary.EvidenceDigest)
                {
                    ids.Add(previous.AssessmentId);
                    continue;
                }
                await AppendAssessmentAsync(db, tx, scope, actor, assessment.Summary, assessment.Evidence, ct).ConfigureAwait(false);
                ids.Add(assessment.Summary.AssessmentId);
                inserted++;
            }
            await using var pointer = SyncCommand(db, tx, scope, $"""
                INSERT INTO {Qualified("financial_balance_refresh")}
                    (scope_key,account_id,currency,checkpoint_version,statement_version,assessment_ids)
                VALUES (@scope,@account,@currency,@checkpoint,@stamp,@ids)
                ON CONFLICT (scope_key,account_id,currency) DO UPDATE
                SET checkpoint_version=excluded.checkpoint_version,statement_version=excluded.statement_version,
                    assessment_ids=excluded.assessment_ids,refreshed_at=clock_timestamp()
                """, ("account", account.AccountId), ("currency", account.Currency), ("checkpoint", source.Checkpoint),
                ("stamp", source.Stamp), ("ids", ids.ToArray()));
            await pointer.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return inserted;
    }

    private async Task<BalanceSource?> ReadBalanceSourceAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        FinancialSyncScope scope, FinancialAccountBinding account, CancellationToken ct)
    {
        var binding = await StatementBindingAsync(db, tx, scope, account, ct).ConfigureAwait(false);
        // Both the stage and disposition of a retained statement invalidate the display. A
        // legacy statement has immutable membership, so adding a header changes the watermark.
        await using var cmd = SyncCommand(db, tx, scope, $"""
            SELECT c.version,r.receipt_id,
                (SELECT count(*) FROM {Qualified("bank_statement_batch")} b
                  WHERE b.account_id=@account AND NOT b.transaction_feed),
                (SELECT coalesce(sum(version),0)::bigint FROM {Qualified("bank_statement_import")}
                  WHERE account_id=@account AND scope_key=@binding),
                (SELECT max((x.published_at AT TIME ZONE 'UTC')::date)
                   FROM {Qualified("financial_sync_receipt")} x
                   LEFT JOIN LATERAL (
                       SELECT count(DISTINCT e.evidence->>'sourceOrdinal') AS n,
                           bool_or(e.evidence->>'accountId' IS NULL OR
                               (e.evidence->>'accountId')::uuid=@account) AS affected
                       FROM {Qualified("financial_import_exception")} e
                       JOIN {Qualified("financial_import_exception_decision")} d USING(issue_id)
                       JOIN {Qualified("financial_sync_evaluation")} v ON v.run_id=e.run_id AND v.version=e.version
                       WHERE e.run_id=x.run_id AND v.attempt=(x.evidence->>'attempt')::int
                         AND d.decision->>'action'='Exclude'
                   ) excluded ON true
                   WHERE x.scope_key=c.scope_key AND (x.evidence->'counts'->>'excluded')::int>0
                     AND (excluded.affected OR excluded.n<>(x.evidence->'counts'->>'excluded')::int)),
                f.checkpoint_version,f.statement_version,f.assessment_ids
            FROM {Qualified("financial_sync_checkpoint")} c
            JOIN {Qualified("financial_sync_receipt")} r ON r.scope_key=c.scope_key AND r.checkpoint_version=c.version
            LEFT JOIN {Qualified("financial_balance_refresh")} f
              ON f.scope_key=c.scope_key AND f.account_id=@account AND f.currency=@currency
            WHERE c.scope_key=@scope AND c.tenant_id=@tenant AND c.company_id=@company
              AND c.last_run_id=r.run_id AND c.version>0
            """, ("account", account.AccountId), ("binding", binding.Key), ("tenant", scope.TenantId),
            ("company", scope.CompanyId), ("currency", account.Currency));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return null;
        var stamp = FormattableString.Invariant($"{binding.Key}|{reader.GetInt64(2)}|{reader.GetInt64(3)}");
        var current = !reader.IsDBNull(5) && reader.GetInt64(5) == reader.GetInt64(0) && reader.GetString(6) == stamp;
        return new(reader.GetInt64(0), reader.GetGuid(1), binding, stamp,
            reader.IsDBNull(4) ? null : reader.GetFieldValue<DateOnly>(4), current,
            reader.IsDBNull(7) ? [] : reader.GetFieldValue<Guid[]>(7));
    }

    private sealed record BalanceRevision(FinancialTransactionRevision Row, bool Current);
    private async Task<List<BalanceRevision>> ReadBalanceRevisionsAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        FinancialSyncScope scope, FinancialAccountBinding account, CancellationToken ct)
    {
        await using var cmd = SyncCommand(db, tx, scope, $"""
            SELECT r.evidence::text,r.source_key,r.revision,s.line_id,c.revision
            FROM {Qualified("financial_transaction_revision")} r
            JOIN {Qualified("financial_source_transaction")} s USING(scope_key,source_key)
            JOIN {Qualified("financial_transaction_current")} c USING(source_key)
            WHERE r.scope_key=@scope AND s.account_id=@account ORDER BY r.source_key,r.revision
            """, ("account", account.AccountId));
        var rows = new List<BalanceRevision>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = Decode<FinancialTransactionRevision>(reader.GetString(0));
            var observation = row.Observation;
            if (row.AccountId != account.AccountId || row.SourceKey != reader.GetString(1) ||
                row.Revision != reader.GetInt32(2) || row.LineId != reader.GetGuid(3) ||
                account.ExternalAccountId != observation.ExternalAccountId ||
                scope.SourceKey(account.ExternalAccountId, observation.TransactionId) != row.SourceKey ||
                row.Revision > reader.GetInt32(4))
                throw new InvalidDataException("Financial balance evidence is outside the current account mapping.");
            rows.Add(new(row, row.Revision == reader.GetInt32(4)));
        }
        return rows;
    }

    // A re-dated revision affects both its old and new windows. Partition once so a long
    // statement history does not rescan the entire stream for every pair of closes.
    private static Dictionary<DateOnly, List<BalanceRevision>> PartitionByClose(
        IReadOnlyList<StatementClose> closes, IReadOnlyList<BalanceRevision> revisions)
    {
        var dates = closes.Select(c => c.Date).Reverse().ToArray();
        var windows = new Dictionary<DateOnly, List<BalanceRevision>>();
        if (dates.Length < 2)
            return windows;
        foreach (var revision in revisions)
        {
            var current = Bucket(revision.Row.Observation.BookingDate);
            var previous = Bucket(revision.Row.PreviousDate);
            if (current is not null)
                current.Add(revision);
            if (previous is not null && !ReferenceEquals(previous, current))
                previous.Add(revision);
        }
        return windows;

        List<BalanceRevision>? Bucket(DateOnly? date)
        {
            if (!date.HasValue || date <= dates[0] || date > dates[^1])
                return null;
            var index = Array.BinarySearch(dates, date.Value);
            var end = dates[index >= 0 ? index : ~index];
            if (!windows.TryGetValue(end, out var rows))
                windows.Add(end, rows = []);
            return rows;
        }
    }

    private static (FinancialBalanceAssessment Summary, string Evidence) CompareWindow(FinancialAccountBinding account,
        BalanceSource source, StatementClose? opening, StatementClose? closing,
        IReadOnlyList<BalanceRevision> contributors, FinancialBalanceAssessment? previous, bool invalid)
    {
        bool Inside(DateOnly? date) => date > opening?.Date && date <= closing?.Date;
        var movements = contributors.Where(r => r.Current && r.Row.Observation.IsPosted &&
                Inside(r.Row.Observation.BookingDate)).Select(r => r.Row.Observation).ToArray();
        var reason = closing is null ? FinancialBalanceReason.MissingClosing :
            closing.Reason != FinancialBalanceReason.Compared ? closing.Reason :
            opening is null ? FinancialBalanceReason.MissingOpening :
            opening.Reason != FinancialBalanceReason.Compared ? opening.Reason :
            invalid ? FinancialBalanceReason.InvalidActivity :
            // An unknown removal has no trusted original date. A booked close at or
            // after the published exclusion supplies a fresh baseline for later windows.
            opening.Date < source.ExcludedThrough ? FinancialBalanceReason.ExcludedActivity :
            contributors.Any(r => r.Row.Observation.IsPosted && Inside(r.Row.Observation.BookingDate))
                ? FinancialBalanceReason.Compared : FinancialBalanceReason.MissingCoverage;
        var control = FinancialBalanceControl.Compare(account.AccountId, account.Currency,
            opening?.Date.AddDays(1), closing?.Date, opening?.Balance, closing?.Balance,
            invalid ? [] : movements.Select(m => m.ProviderAmount!.Value),
            opening?.BatchId, closing?.BatchId, reason == FinancialBalanceReason.Compared);
        var evidence = Evidence(new
        {
            source.Binding.Key,
            opening,
            closing,
            ExcludedThrough = reason == FinancialBalanceReason.ExcludedActivity ? source.ExcludedThrough : null,
            reason,
            control,
            Contributors = contributors.Select(r => new
            {
                r.Row.SourceKey,
                r.Row.LineId,
                r.Row.Revision,
                r.Current,
                r.Row.Observation.Operation,
                r.Row.Observation.Pending,
                r.Row.PreviousDate,
                r.Row.Observation.BookingDate,
                r.Row.Observation.ProviderAmount
            })
        });
        return (new(Guid.NewGuid(), previous?.AssessmentId, DateTimeOffset.UtcNow, source.Checkpoint,
            source.Receipt, opening?.Revision, closing?.Revision, movements.Length, Sha256Digest.ComputeUtf8(evidence),
            reason, control), evidence);
    }

    private async Task AppendAssessmentAsync(NpgsqlConnection db, NpgsqlTransaction tx, FinancialSyncScope scope,
        string actor, FinancialBalanceAssessment item, string evidence, CancellationToken ct)
    {
        var control = item.Control;
        await using var insert = SyncCommand(db, tx, scope, $"""
            INSERT INTO {Qualified("financial_balance_assessment")}
              (assessment_id,scope_key,account_id,currency,window_key,previous_assessment_id,feed_receipt_id,
               checkpoint_version,evidence_digest,evidence,assessment,actor,recorded_at)
            VALUES (@id,@scope,@account,@currency,@window,@prior,@receipt,@checkpoint,@digest,@evidence::jsonb,
                    @assessment::jsonb,@actor,@time)
            """, ("id", item.AssessmentId), ("account", control.AccountId), ("currency", control.Currency),
            ("window", control.Through?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unanchored"),
            ("prior", item.PreviousAssessmentId), ("receipt", item.FeedReceiptId), ("checkpoint", item.CheckpointVersion),
            ("digest", item.EvidenceDigest), ("evidence", evidence), ("assessment", Evidence(item)),
            ("actor", actor), ("time", item.RecordedAt));
        await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<FinancialBalanceAssessment>> ReadAssessmentSetAsync(
        NpgsqlConnection db, NpgsqlTransaction tx, FinancialSyncScope scope, FinancialAccountBinding account,
        Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0)
            return [];
        await using var cmd = SyncCommand(db, tx, scope, $"""
            SELECT assessment::text,assessment_id,evidence_digest,feed_receipt_id,checkpoint_version
            FROM {Qualified("financial_balance_assessment")}
            WHERE scope_key=@scope AND account_id=@account AND currency=@currency AND assessment_id=ANY(@ids)
            ORDER BY window_key DESC
            """, ("account", account.AccountId), ("currency", account.Currency), ("ids", ids));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<FinancialBalanceAssessment>(ids.Length);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var summary = Decode<FinancialBalanceAssessment>(reader.GetString(0));
            if (summary.AssessmentId != reader.GetGuid(1) || summary.EvidenceDigest != reader.GetString(2) ||
                summary.FeedReceiptId != reader.GetGuid(3) || summary.CheckpointVersion != reader.GetInt64(4) ||
                summary.Control.AccountId != account.AccountId || summary.Control.Currency != account.Currency)
                throw new InvalidDataException("Invalid financial balance evidence.");
            result.Add(summary);
        }
        if (result.Count != ids.Length)
            throw new InvalidDataException("Financial balance assessment history is incomplete.");
        return result;
    }

    private async Task<FinancialRunDetail> WithAssessmentsAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        FinancialMonitorScope access, FinancialRunDetail detail, CancellationToken ct)
    {
        await using var check = SyncCommand(db, tx, access.Scope,
            $"SELECT 1 FROM {Qualified("financial_sync_checkpoint")} WHERE scope_key=@scope AND version>0");
        if (await check.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
            return detail;
        var assessments = new List<FinancialBalanceAssessment>();
        var pending = false;
        foreach (var account in access.Accounts)
        {
            var source = await ReadBalanceSourceAsync(db, tx, access.Scope, account, ct).ConfigureAwait(false);
            if (source is null || !source.Current)
            {
                pending = true;
                continue;
            }
            var current = await ReadAssessmentSetAsync(db, tx, access.Scope, account, source.AssessmentIds, ct).ConfigureAwait(false);
            assessments.AddRange(current);
        }
        return detail with { BalanceAssessments = assessments, BalanceRefreshPending = pending };
    }
}
