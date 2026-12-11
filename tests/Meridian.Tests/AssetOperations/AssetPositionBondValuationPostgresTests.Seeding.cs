using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Tests.SecurityMaster;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.Tests.AssetOperations;

public sealed partial class AssetPositionBondValuationPostgresTests
{
    private sealed partial class BondDatabase
    {
        private static readonly JsonSerializerOptions HistoricalJson = new(JsonSerializerDefaults.Web)
        { Converters = { new JsonStringEnumConverter() } };

        private async Task SeedHistoricalAcquisitionAsync(CancellationToken ct)
        {
            // Historical read fixture only: original posted journal is written through the real
            // journal store; these inserts represent its already-committed immutable acquisition
            // receipt. No trigger is disabled and no posting-approval workflow is claimed here.
            var lot = _fixture.Lots.Single();
            var birth = _fixture.Birth;
            var mutation = birth.Mutations.Single();
            await using var connection = new NpgsqlConnection(_ledgerOptions.ConnectionString);
            await connection.OpenAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"""
                insert into "{_ledgerOptions.SchemaName}".atomic_tax_lot_posting_batches
                    (mutation_batch_id, ledger_book_id, period_id, journal_entry_id, source_event_id,
                     idempotency_key, canonical_fingerprint, expected_period_version, mutation_kind,
                     retained_evidence, created_at, security_id, book_position_id)
                values (@batch, @book, @period, @journal, @event, 'synthetic-bullet-acquisition',
                        @fingerprint, 1, 'Acquisition', @evidence, @at, @security, @position);
                insert into "{_ledgerOptions.SchemaName}".tax_lots
                    (tax_lot_record_id, ledger_book_id, account_name, account_type, symbol,
                     financial_account_id, account_security_id, lot_id, acquired_date,
                     original_quantity, open_quantity, unit_cost, currency, source_journal_entry_id,
                     evidence_ref, version, originating_mutation_batch_id, last_mutation_batch_id,
                     created_at, updated_at, security_id, book_position_id, original_face, booked_factor,
                     par_basis, acquisition_terms)
                values (@lot, @book, @account, 'Asset', @symbol, @owner, @account_security, @lot_name, @acquired,
                        10000, 10000, 97, @currency, @journal, @evidence_id, 1, @batch, @batch,
                        @at, @at, @security, @position, 1000000, 1, 100, @acquisition);
                insert into "{_ledgerOptions.SchemaName}".tax_lot_mutations
                    (mutation_record_id, mutation_batch_id, mutation_kind, tax_lot_record_id, lot_id,
                     selection_ordinal, quantity_before, quantity_delta, quantity_after, unit_cost,
                     cost_basis, expected_version, result_version, selection_evidence_id, retained_evidence,
                     journal_entry_id, source_event_id, lot_snapshot_after, recorded_at, security_id, book_position_id)
                values (@mutation, @batch, 'Acquisition', @lot, @lot_name, 0, 0, 10000, 10000, 97, 970000,
                        0, 1, @evidence_id, @evidence, @journal, @event, @snapshot, @at, @security, @position);
                """;
            command.Parameters.AddWithValue("batch", birth.MutationBatchId);
            command.Parameters.AddWithValue("book", lot.LedgerBookId);
            command.Parameters.AddWithValue("period", birth.Journal.PeriodId);
            command.Parameters.AddWithValue("journal", birth.Journal.Entry.JournalEntryId);
            command.Parameters.AddWithValue("event", AssetBondValuationFixture.BirthEventId);
            command.Parameters.AddWithValue("fingerprint", birth.CanonicalFingerprint);
            command.Parameters.AddWithValue("evidence", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(birth.RetainedEvidence, HistoricalJson));
            command.Parameters.AddWithValue("at", lot.CreatedAt);
            command.Parameters.AddWithValue("security", lot.SecurityId);
            command.Parameters.AddWithValue("position", lot.BookPositionId);
            command.Parameters.AddWithValue("lot", lot.TaxLotRecordId);
            command.Parameters.AddWithValue("account", lot.Account.Name);
            command.Parameters.AddWithValue("symbol", NpgsqlDbType.Text, (object?)lot.Account.Symbol ?? DBNull.Value);
            command.Parameters.AddWithValue("account_security", NpgsqlDbType.Uuid, (object?)lot.Account.SecurityId ?? DBNull.Value);
            command.Parameters.AddWithValue("owner", lot.Account.FinancialAccountId!);
            command.Parameters.AddWithValue("lot_name", lot.LotId);
            command.Parameters.AddWithValue("acquired", lot.AcquiredDate);
            command.Parameters.AddWithValue("currency", lot.Currency);
            command.Parameters.AddWithValue("evidence_id", lot.EvidenceRef!);
            command.Parameters.AddWithValue("acquisition", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(lot.Acquisition));
            command.Parameters.AddWithValue("mutation", mutation.MutationRecordId);
            command.Parameters.AddWithValue("snapshot", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(lot, HistoricalJson));
            await command.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
        }

        private async Task SeedHistoricalCouponAsync(BondCouponRecognitionReceiptDto receipt, CancellationToken ct)
        {
            // The posted receipt remains linked to the actual journal and the exact real retained
            // source artifact. Synthetic seeding exercises reads; native posting has its own gates.
            await using var connection = new NpgsqlConnection(_ledgerOptions.ConnectionString);
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                insert into "{_ledgerOptions.SchemaName}".bond_coupon_recognition
                    (receipt_id, ledger_book_id, account_id, tax_lot_record_id, run_id,
                     previous_receipt_id, reverses_receipt_id, journal_entry_id, posted_at, payload)
                values (@receipt, @book, @account, @lot, @run, null, null, @journal, @at, @payload);
                """;
            command.Parameters.AddWithValue("receipt", receipt.ReceiptId);
            command.Parameters.AddWithValue("book", AssetBondValuationFixture.BookId);
            command.Parameters.AddWithValue("account", Guid.Parse(AssetBondValuationFixture.AccountId));
            command.Parameters.AddWithValue("lot", AssetBondValuationFixture.LotId);
            command.Parameters.AddWithValue("run", receipt.Instruction.Request.RunId);
            command.Parameters.AddWithValue("journal", receipt.JournalEntryId);
            command.Parameters.AddWithValue("at", receipt.PostedAtUtc);
            command.Parameters.AddWithValue("payload",
                JsonSerializer.Serialize(receipt, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            await command.ExecuteNonQueryAsync(ct);
        }
    }
}
