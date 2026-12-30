using System.Text.Json;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

internal readonly record struct LedgerMutationBatchId(Guid Value);

internal sealed record StoredAtomicTaxLotBatch(
    Guid MutationBatchId,
    Guid LedgerBookId,
    Guid PeriodId,
    Guid JournalEntryId,
    Guid SourceEventId,
    string IdempotencyKey,
    string CanonicalFingerprint,
    long ExpectedPeriodVersion,
    AtomicTaxLotMutationKind MutationKind,
    IReadOnlyList<RetainedEvidenceIdentityDto> RetainedEvidence,
    Guid? CorrectsMutationBatchId,
    string? ReliefMethod,
    string? PolicyRevision,
    DateTimeOffset CreatedAt,
    Guid SecurityId,
    Guid BookPositionId,
    OpenLotSuccessorInstructionDto? CorporateAction,
    OpenLotCapitalReturnInstructionDto? CapitalReturn,
    OpenLotFactorPaydownInstructionDto? FactorPaydown,
    LedgerAccountRekeyInstruction? AccountRekey);

/// <summary>
/// Reads retained tax-lot evidence using the posting transaction. Only the
/// collision query locks batches, in the same order as the posting protocol.
/// </summary>
internal sealed class PostgresAtomicTaxLotReader(Func<string, string> qualify, JsonSerializerOptions jsonOptions)
{
    // Keep the ordinals in ReadStoredAtomicTaxLotBatch identical for both paths.
    private const string BatchProjection = """
        select mutation_batch_id,
               ledger_book_id,
               period_id,
               journal_entry_id,
               source_event_id,
               idempotency_key,
               canonical_fingerprint,
               expected_period_version,
               mutation_kind,
               retained_evidence::text,
               corrects_mutation_batch_id,
               relief_method,
               policy_revision,
               created_at,
               security_id,
               book_position_id,
               corporate_action_instruction::text,
               capital_return_instruction::text,
               factor_paydown_instruction::text,
               account_rekey_instruction::text
        """;

    internal async Task<IReadOnlyList<StoredAtomicTaxLotBatch>> LockCollisionsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        AtomicTaxLotJournalCommand command,
        CancellationToken ct)
    {
        await using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText =
            $"""
            {BatchProjection}
            from {qualify("atomic_tax_lot_posting_batches")}
            where mutation_batch_id = @mutation_batch_id
               or journal_entry_id = @journal_entry_id
               or (ledger_book_id = @ledger_book_id and source_event_id = @source_event_id)
               or (ledger_book_id = @ledger_book_id and lower(trim(idempotency_key)) = lower(trim(@idempotency_key)))
            order by mutation_batch_id
            for update;
            """;
        LedgerPersistenceValues.AddAtomicBatchIdentityParameters(query, command);

        var batches = new List<StoredAtomicTaxLotBatch>();
        await using var reader = await query.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            batches.Add(ReadStoredAtomicTaxLotBatch(reader));
        }

        return batches;
    }

    internal async Task<StoredAtomicTaxLotBatch?> LoadBatchAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerMutationBatchId mutationBatchId,
        CancellationToken ct)
    {
        await using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText =
            $"""
            {BatchProjection}
            from {qualify("atomic_tax_lot_posting_batches")}
            where mutation_batch_id = @mutation_batch_id;
            """;
        query.Parameters.AddWithValue("mutation_batch_id", mutationBatchId.Value);

        await using var reader = await query.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? ReadStoredAtomicTaxLotBatch(reader)
            : null;
    }

    internal async Task<IReadOnlyList<LedgerTaxLotMutationRecord>> LoadMutationsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerMutationBatchId mutationBatchId,
        CancellationToken ct)
    {
        await using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText =
            $"""
            select mutation_record_id,
                   mutation_batch_id,
                   mutation_kind,
                   tax_lot_record_id,
                   lot_id,
                   selection_ordinal,
                   quantity_before,
                   quantity_delta,
                   quantity_after,
                   unit_cost,
                   cost_basis,
                   expected_version,
                   result_version,
                   selection_evidence_id,
                   retained_evidence::text,
                   journal_entry_id,
                   source_event_id,
                   corrects_mutation_batch_id,
                   relief_method,
                   policy_revision,
                   lot_snapshot_before::text,
                   lot_snapshot_after::text,
                   recorded_at,
                   security_id,
                   book_position_id
            from {qualify("tax_lot_mutations")}
            where mutation_batch_id = @mutation_batch_id
            order by selection_ordinal;
            """;
        query.Parameters.AddWithValue("mutation_batch_id", mutationBatchId.Value);

        var mutations = new List<LedgerTaxLotMutationRecord>();
        await using var reader = await query.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var lotBefore = reader.IsDBNull(20)
                ? null
                : LedgerPersistenceValues.DeserializeTaxLotSnapshot(reader.GetString(20), jsonOptions);
            var lotAfter = LedgerPersistenceValues.DeserializeTaxLotSnapshot(reader.GetString(21), jsonOptions);
            mutations.Add(new LedgerTaxLotMutationRecord(
                reader.GetGuid(0),
                reader.GetGuid(1),
                Enum.Parse<AtomicTaxLotMutationKind>(reader.GetString(2), ignoreCase: false),
                reader.GetGuid(3),
                reader.GetString(4),
                reader.GetInt32(5),
                reader.ReadLedgerDecimal(6),
                reader.ReadLedgerDecimal(7),
                reader.ReadLedgerDecimal(8),
                reader.ReadLedgerDecimal(9),
                reader.ReadLedgerDecimal(10),
                reader.GetInt64(11),
                reader.GetInt64(12),
                reader.GetString(13),
                reader.GetGuid(15),
                reader.GetGuid(16),
                DeserializeRetainedEvidence(reader.GetString(14)),
                LedgerPersistenceValues.ReadUtcDateTimeOffset(reader, 22),
                lotBefore,
                lotAfter,
                reader.IsDBNull(17) ? null : reader.GetGuid(17),
                reader.IsDBNull(18) ? null : reader.GetString(18),
                reader.IsDBNull(19) ? null : reader.GetString(19),
                reader.GetGuid(23),
                reader.GetGuid(24)));
        }

        return mutations;
    }

    private StoredAtomicTaxLotBatch ReadStoredAtomicTaxLotBatch(NpgsqlDataReader reader)
        => new(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetGuid(2),
            reader.GetGuid(3),
            reader.GetGuid(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetInt64(7),
            Enum.Parse<AtomicTaxLotMutationKind>(reader.GetString(8), ignoreCase: false),
            DeserializeRetainedEvidence(reader.GetString(9)),
            reader.IsDBNull(10) ? null : reader.GetGuid(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            LedgerPersistenceValues.ReadUtcDateTimeOffset(reader, 13),
            reader.GetGuid(14),
            reader.GetGuid(15),
            reader.IsDBNull(16) ? null : JsonSerializer.Deserialize<OpenLotSuccessorInstructionDto>(reader.GetString(16), jsonOptions),
            reader.IsDBNull(17) ? null : JsonSerializer.Deserialize<OpenLotCapitalReturnInstructionDto>(reader.GetString(17), jsonOptions),
            reader.IsDBNull(18) ? null : JsonSerializer.Deserialize<OpenLotFactorPaydownInstructionDto>(reader.GetString(18), jsonOptions),
            reader.IsDBNull(19) ? null : JsonSerializer.Deserialize<LedgerAccountRekeyInstruction>(reader.GetString(19), jsonOptions));

    private IReadOnlyList<RetainedEvidenceIdentityDto> DeserializeRetainedEvidence(string json)
        => JsonSerializer.Deserialize<RetainedEvidenceIdentityDto[]>(json, jsonOptions)
           ?? throw new InvalidOperationException("Stored atomic tax-lot evidence is invalid.");
}
