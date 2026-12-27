using System.Data;
using System.Text.Json;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Integrity;
using Npgsql;

namespace Meridian.Storage.DirectLending;

public sealed partial class PostgresDirectLendingStateStore : IServicerRemittanceStore
{
    public async Task<RemittanceSnapshot> LoadRemittanceStateAsync(CancellationToken ct = default)
    {
        // A receipt may have committed after dispatch and before the caller recorded its outcome.
        // Never pair an old snapshot with a newer receipt set (or the reverse).
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select version, state_json::text,
                   exists (select 1 from {Qualified("servicer_statement_import_batch")})
            from {Qualified("servicer_remittance_state")} where singleton;

            select owner_id, attempt_id, command_id, loan_id, event_id, intent_hash, fence::text
            from {Qualified("servicer_remittance_receipt")};

            select t.servicer_report_batch_id, b.file_hash, array_agg(t.servicer_transaction_line_id)
            from {Qualified("servicer_remittance_transaction_line")} t
            left join {Qualified("servicer_report_batch")} b using (servicer_report_batch_id)
            group by t.servicer_report_batch_id, b.file_hash;
            """;

        var receipts = new List<RemittanceReceipt>();
        var reports = new Dictionary<Guid, RemittanceReportEvidence>();
        RemittanceSnapshot snapshot;
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidDataException("Remittance state is missing. Restore the authoritative statement history.");

            long version = reader.GetInt64(0);
            string? json = reader.IsDBNull(1) ? null : reader.GetString(1);
            bool legacy = reader.GetBoolean(2);

            await reader.NextResultAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                receipts.Add(new RemittanceReceipt(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
                    reader.GetGuid(3), reader.GetGuid(4), reader.GetString(5))
                {
                    Fence = JsonSerializer.Deserialize<RemittanceFence>(reader.GetString(6), JsonOptions)
                        ?? throw new InvalidDataException("The committed remittance has no retained authorization.")
                });
            }

            await reader.NextResultAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                reports.Add(reader.GetGuid(0), new RemittanceReportEvidence(
                    reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetFieldValue<Guid[]>(2)));
            }

            snapshot = new RemittanceSnapshot(version, json, receipts)
            {
                TransactionReportIds = reports.Keys.ToArray(),
                TransactionReports = reports,
                HasLegacyIntake = legacy
            };
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return snapshot;
    }

    public async Task<bool> TrySaveRemittanceStateAsync(
        long expectedVersion,
        string json,
        IReadOnlyList<RemittanceFence> activeClaims,
        RemittanceReport? report,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        ArgumentNullException.ThrowIfNull(activeClaims);
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Take the same lock as the financial transaction. PostgreSQL rechecks the version
        // after waiting for a concurrent writer. All following changes roll back together.
        command.CommandText =
            $"""
            update {Qualified("servicer_remittance_state")}
            set version = version + 1, state_json = cast(@json as json)
            where singleton and version = @expected;
            """;
        command.Parameters.AddWithValue("json", json);
        command.Parameters.AddWithValue("expected", expectedVersion);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            return false;

        if (report is not null)
        {
            if (report.Batch.ServicerReportBatchId == Guid.Empty || report.Lines.Count == 0
                || report.Batch.RowCount != report.Lines.Count
                || report.Lines.Any(line => line.ServicerReportBatchId != report.Batch.ServicerReportBatchId
                    || line.ServicerTransactionLineId == Guid.Empty || line.LoanId == Guid.Empty))
                throw new InvalidDataException("The remittance report must contain only its own identified transaction lines.");

            await InsertServicerBatchAsync(connection, transaction, report.Batch, [], report.Lines, ct).ConfigureAwait(false);
        }

        // Only the disposable authorization index is rebuilt. All original attempts, including
        // held and resolved attempts, remain in the versioned statement document.
        command.Parameters.Clear();
        command.CommandText = $"delete from {Qualified("servicer_remittance_claim")};";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (activeClaims.Count > 0)
        {
            foreach (var claim in activeClaims)
                ValidateRemittanceClaim(claim);

            command.CommandText =
                $"""
                insert into {Qualified("servicer_remittance_claim")}(owner_id, attempt_id, command_id, loan_id, fence)
                select (f->>'ownerId')::uuid, (f->>'attemptId')::uuid, (f->>'commandId')::uuid, (f->>'loanId')::uuid, f
                from jsonb_array_elements(cast(@claims as jsonb)) as claims(f)
                where not exists (select 1 from {Qualified("servicer_remittance_receipt")}
                                  where owner_id = (f->>'ownerId')::uuid);
                """;
            command.Parameters.AddWithValue("claims", JsonSerializer.Serialize(activeClaims, JsonOptions));
            if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != activeClaims.Count)
                throw new InvalidDataException("A committed remittance cannot be authorized again.");
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    private static void ValidateRemittanceClaim(RemittanceFence claim)
    {
        if (claim.OwnerId == Guid.Empty || claim.AttemptId == Guid.Empty || claim.CommandId == Guid.Empty
            || claim.LoanId == Guid.Empty || claim.LedgerBookId == Guid.Empty || claim.Revision <= 0 || claim.AggregateVersion < 0
            || claim.TermsVersion <= 0 || string.IsNullOrWhiteSpace(claim.TermsHash) || claim.MappingGeneration < 0
            || !Sha256Digest.IsCanonical(claim.IntentHash) || !Sha256Digest.IsCanonical(claim.RequestHash)
            || claim.EventType is not ("loan.principal-payment-applied" or "loan.mixed-payment-applied"
                or "loan.fee-assessed" or "loan.prepayment-penalty-charged"))
            throw new InvalidDataException("Incomplete remittance authorization.");
    }

    private async Task RequireRemittanceReplayAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, RemittanceFence claim, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select exists (select 1 from {Qualified("servicer_remittance_receipt")}
                           where owner_id = @owner and fence = cast(@fence as jsonb));
            """;
        command.Parameters.AddWithValue("owner", claim.OwnerId);
        command.Parameters.AddWithValue("fence", JsonSerializer.Serialize(claim, JsonOptions));
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
            throw RemittanceConflict();
    }

    private async Task ConsumeRemittanceClaimAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, RemittanceFence claim,
        LoanContractDetailDto contract, long expectedVersion, CancellationToken ct)
    {
        if (claim.AggregateVersion != expectedVersion || contract.LoanId != claim.LoanId || contract.Status != LoanStatus.Active
            || contract.CurrentTermsVersion != claim.TermsVersion
            || contract.TermsVersions.SingleOrDefault(t => t.VersionNumber == claim.TermsVersion)?.TermsHash != claim.TermsHash)
            throw RemittanceConflict();

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Bump the CAS token even though the encoded workflow has not advanced yet. A worker
        // proving non-commit or accepting a correction must reload after a financial commit.
        command.CommandText =
            $"""
            update {Qualified("servicer_remittance_state")} set version = version + 1
            where singleton and version > 0;
            """;
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw RemittanceConflict();

        // Exact JSON equality binds the revision, attempt, command, target, request, terms and
        // mapping generation that were authorized together. A hold or revocation removes this row.
        command.CommandText =
            $"""
            delete from {Qualified("servicer_remittance_claim")}
            where owner_id = @owner and loan_id = @loan and fence = cast(@fence as jsonb)
              and not exists (select 1 from {Qualified("servicer_remittance_receipt")} where owner_id = @owner)
              and exists (
                  select 1 from {Qualified("loan_contract")} c
                  join {Qualified("loan_terms_version")} t on c.loan_id = t.loan_id and c.current_terms_version = t.terms_version
                  where c.loan_id = @loan and c.aggregate_version = @expected and c.status = 'Active'
                    and c.current_terms_version = @terms and t.terms_hash = @hash
              );
            """;
        command.Parameters.AddWithValue("owner", claim.OwnerId);
        command.Parameters.AddWithValue("loan", claim.LoanId);
        command.Parameters.AddWithValue("fence", JsonSerializer.Serialize(claim, JsonOptions));
        command.Parameters.AddWithValue("expected", expectedVersion);
        command.Parameters.AddWithValue("terms", claim.TermsVersion);
        command.Parameters.AddWithValue("hash", claim.TermsHash);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw RemittanceConflict();
    }

    private async Task RecordRemittanceReceiptAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, RemittanceFence claim, Guid eventId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("servicer_remittance_receipt")}
                (owner_id, attempt_id, command_id, loan_id, event_id, intent_hash, fence)
            values (@owner, @attempt, @command, @loan, @event, @intent, cast(@fence as jsonb));
            """;
        command.Parameters.AddWithValue("owner", claim.OwnerId);
        command.Parameters.AddWithValue("attempt", claim.AttemptId);
        command.Parameters.AddWithValue("command", claim.CommandId);
        command.Parameters.AddWithValue("loan", claim.LoanId);
        command.Parameters.AddWithValue("event", eventId);
        command.Parameters.AddWithValue("intent", claim.IntentHash);
        command.Parameters.AddWithValue("fence", JsonSerializer.Serialize(claim, JsonOptions));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static DirectLendingCommandException RemittanceConflict() => new(
        new DirectLendingCommandError(DirectLendingErrorCode.ConcurrencyConflict,
            "The remittance authorization is stale or does not match this servicing command."));
}
