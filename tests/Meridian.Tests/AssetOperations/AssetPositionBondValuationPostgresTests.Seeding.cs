using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Storage.Ledger;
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

        private async Task InsertHistoricalJournalAsync(LedgerJournalEntryRecord journal, CancellationToken ct)
        {
            // This represents immutable pre-existing history, not a new posting command. Keep
            // native accounts and typed evidence unchanged; do not manufacture approval/lineage
            // tags to pass today's generic posting guard. Production reads are the behavior under
            // test. The normal parent/leg seal, balance and immutability triggers remain active.
            await using var connection = new NpgsqlConnection(_ledgerOptions.ConnectionString);
            await connection.OpenAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = $"""
                    insert into "{_ledgerOptions.SchemaName}".journal_entries
                        (journal_entry_id, aggregate_id, period_id, command_id, correlation_id,
                         accounting_basis, accounting_policy_id, accounting_policy_version, rule_id,
                         rule_version, source_event_id, source_journal_entry_id, posting_kind,
                         adjustment_approval_metadata, occurred_at, description, metadata, created_at)
                    values (@journal, @aggregate, @period, @command, @correlation, @basis, @policy,
                            @policy_version, @rule, @rule_version, @source, @source_journal, @posting_kind,
                            @approval, @at, @description, @metadata, @created_at);
                    """;
                command.Parameters.AddWithValue("journal", journal.Entry.JournalEntryId);
                command.Parameters.AddWithValue("aggregate", journal.AggregateId);
                command.Parameters.AddWithValue("period", journal.PeriodId);
                command.Parameters.AddWithValue("command", NpgsqlDbType.Uuid, (object?)journal.CommandId ?? DBNull.Value);
                command.Parameters.AddWithValue("correlation", NpgsqlDbType.Uuid, (object?)journal.CorrelationId ?? DBNull.Value);
                command.Parameters.AddWithValue("basis", journal.AccountingBasis.ToString());
                command.Parameters.AddWithValue("policy", journal.AccountingPolicyId);
                command.Parameters.AddWithValue("policy_version", journal.AccountingPolicyVersion);
                command.Parameters.AddWithValue("rule", NpgsqlDbType.Text, (object?)journal.RuleId ?? DBNull.Value);
                command.Parameters.AddWithValue("rule_version", NpgsqlDbType.Text, (object?)journal.RuleVersion ?? DBNull.Value);
                command.Parameters.AddWithValue("source", NpgsqlDbType.Uuid, (object?)journal.SourceEventId ?? DBNull.Value);
                command.Parameters.AddWithValue("source_journal", NpgsqlDbType.Uuid, (object?)journal.SourceJournalEntryId ?? DBNull.Value);
                command.Parameters.AddWithValue("posting_kind", journal.PostingKind.ToString());
                command.Parameters.AddWithValue("approval", NpgsqlDbType.Jsonb, journal.AdjustmentApproval is null
                    ? DBNull.Value : JsonSerializer.Serialize(journal.AdjustmentApproval, HistoricalJson));
                command.Parameters.AddWithValue("at", journal.Entry.Timestamp);
                command.Parameters.AddWithValue("description", journal.Entry.Description);
                command.Parameters.AddWithValue("metadata", NpgsqlDbType.Jsonb,
                    JsonSerializer.Serialize(journal.Entry.Metadata.Normalize(), HistoricalJson));
                command.Parameters.AddWithValue("created_at", journal.CreatedAt);
                await command.ExecuteNonQueryAsync(ct);
            }
            for (var index = 0; index < journal.Entry.Lines.Count; index++)
            {
                var line = journal.Entry.Lines[index];
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"""
                    insert into "{_ledgerOptions.SchemaName}".journal_legs
                        (entry_id, journal_entry_id, line_no, aggregate_id, period_id, command_id,
                         correlation_id, accounting_basis, accounting_policy_id, accounting_policy_version,
                         rule_id, rule_version, source_event_id, source_journal_entry_id, posting_kind,
                         adjustment_approval_metadata, occurred_at, account_name, account_type, symbol,
                         financial_account_id, account_security_id, debit, credit, description, dimensions,
                         transaction_currency, functional_currency, transaction_debit, transaction_credit,
                         fx_rate_to_functional, memo, chart_account)
                    select @entry, journal_entry_id, @line, aggregate_id, period_id, command_id,
                           correlation_id, accounting_basis, accounting_policy_id, accounting_policy_version,
                           rule_id, rule_version, source_event_id, source_journal_entry_id, posting_kind,
                           adjustment_approval_metadata, @at, @account, @type, @symbol, @owner,
                           @account_security, @debit, @credit, @description, @dimensions,
                           @transaction_currency, @functional_currency, @transaction_debit,
                           @transaction_credit, @fx, @memo, @chart
                    from "{_ledgerOptions.SchemaName}".journal_entries where journal_entry_id = @journal;
                    """;
                command.Parameters.AddWithValue("journal", line.JournalEntryId);
                command.Parameters.AddWithValue("entry", line.EntryId);
                command.Parameters.AddWithValue("line", index + 1);
                command.Parameters.AddWithValue("at", line.Timestamp);
                command.Parameters.AddWithValue("account", line.Account.Name);
                command.Parameters.AddWithValue("type", line.Account.AccountType.ToString());
                command.Parameters.AddWithValue("symbol", NpgsqlDbType.Text, (object?)line.Account.Symbol ?? DBNull.Value);
                command.Parameters.AddWithValue("owner", NpgsqlDbType.Text, (object?)line.Account.FinancialAccountId ?? DBNull.Value);
                command.Parameters.AddWithValue("account_security", NpgsqlDbType.Uuid, (object?)line.Account.SecurityId ?? DBNull.Value);
                command.Parameters.AddWithValue("debit", line.Debit);
                command.Parameters.AddWithValue("credit", line.Credit);
                command.Parameters.AddWithValue("description", line.Description);
                command.Parameters.AddWithValue("dimensions", NpgsqlDbType.Jsonb, line.Dimensions is null
                    ? DBNull.Value : JsonSerializer.Serialize(line.Dimensions, HistoricalJson));
                command.Parameters.AddWithValue("transaction_currency", NpgsqlDbType.Text, (object?)line.Currency?.TransactionCurrency ?? DBNull.Value);
                command.Parameters.AddWithValue("functional_currency", NpgsqlDbType.Text, (object?)line.Currency?.FunctionalCurrency ?? DBNull.Value);
                command.Parameters.AddWithValue("transaction_debit", NpgsqlDbType.Numeric, (object?)line.Currency?.TransactionDebit ?? DBNull.Value);
                command.Parameters.AddWithValue("transaction_credit", NpgsqlDbType.Numeric, (object?)line.Currency?.TransactionCredit ?? DBNull.Value);
                command.Parameters.AddWithValue("fx", NpgsqlDbType.Numeric, (object?)line.Currency?.FxRateToFunctional ?? DBNull.Value);
                command.Parameters.AddWithValue("memo", NpgsqlDbType.Text, (object?)line.Memo ?? DBNull.Value);
                command.Parameters.AddWithValue("chart", NpgsqlDbType.Jsonb, line.ChartAccount is null
                    ? DBNull.Value : JsonSerializer.Serialize(line.ChartAccount, HistoricalJson));
                await command.ExecuteNonQueryAsync(ct);
            }
            await transaction.CommitAsync(ct);
        }

        private async Task SeedHistoricalAcquisitionAsync(CancellationToken ct)
        {
            // Historical read fixture only: these inserts bind the already-seeded immutable
            // journal to its original acquisition receipt. No trigger is disabled and no
            // posting-approval workflow is claimed here.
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
