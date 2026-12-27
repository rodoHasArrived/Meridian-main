using System.Text.Json;
using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Integrity;
using Meridian.Storage.DirectLending;
using Npgsql;

namespace Meridian.DirectLending.Tests;

public sealed partial class RemittanceIdentityPostgresTests
{
    [DirectLendingDatabaseFact]
    public async Task UpgradeBoth005LayoutsTwice_RetainsLineIdAmountsAndExistingReferences()
    {
        await using var db = await OpenDatabaseAsync();
        foreach (var key in new[] { "servicer_report_line_id", "servicer_transaction_line_id" })
        {
            var schema = db.CreateSchemaName("upgrade");
            var lineId = Guid.NewGuid();
            var batchId = Guid.NewGuid();
            var loanId = Guid.NewGuid();
            var cashId = Guid.NewGuid();
            var payloadHash = Sha256Digest.ComputeUtf8("synthetic v1 receipt");
            var cashKey = key == "servicer_report_line_id" ? "cash_transaction_id" : "cash_txn_id";
            // Fresh databases run operations first. Emulate the workflows-first tables in a new schema.
            var rename = key == "servicer_report_line_id" ? string.Empty : $"""
                alter table {schema}.servicer_transaction_report_line rename column servicer_report_line_id to {key};
                alter table {schema}.cash_transaction rename column cash_transaction_id to {cashKey};
                """;
            await SqlAsync(db, $$"""
                create schema {{schema}};
                create table {{schema}}.servicer_report_batch (like {{db.Schema}}.servicer_report_batch including all);
                create table {{schema}}.servicer_transaction_report_line
                    (like {{db.Schema}}.servicer_transaction_report_line including all);
                create table {{schema}}.cash_transaction (like {{db.Schema}}.cash_transaction including all);
                create table {{schema}}.payment_allocation (like {{db.Schema}}.payment_allocation including all);
                create table {{schema}}.reconciliation_result (like {{db.Schema}}.reconciliation_result including all);
                {{rename}}
                alter table {{schema}}.payment_allocation add foreign key (cash_transaction_id)
                    references {{schema}}.cash_transaction({{cashKey}});
                insert into {{schema}}.cash_transaction
                    ({{cashKey}}, loan_id, transaction_type, effective_date, transaction_date, settlement_date, amount, currency, source_event_id)
                values ('{{cashId}}', '{{loanId}}', 'MixedPayment', '2026-11-30', '2026-11-30', '2026-12-01', 1000, 'USD', '{{Guid.NewGuid()}}');
                insert into {{schema}}.payment_allocation
                    (allocation_id, loan_id, cash_transaction_id, allocation_seq_no, target_type, target_id, allocated_amount, allocation_rule, source_event_id)
                values ('{{Guid.NewGuid()}}', '{{loanId}}', '{{cashId}}', 1, 'Principal', '{{Guid.NewGuid()}}', 900, 'Manual', '{{Guid.NewGuid()}}');
                insert into {{schema}}.servicer_report_batch
                    (servicer_report_batch_id, servicer_name, report_type, source_format, report_as_of_date, file_hash, row_count, status)
                values ('{{batchId}}', 'Synthetic', 'Remittance', 'csv', '2026-11-30', '{{payloadHash}}', 1, 'Validated');
                insert into {{schema}}.servicer_transaction_report_line
                    ({{key}}, servicer_report_batch_id, loan_id, transaction_type, effective_date, gross_amount, raw_payload)
                values ('{{lineId}}', '{{batchId}}', '{{loanId}}', 'Remittance', '2026-11-30', 1000, '{}');
                create table {{schema}}.legacy_evidence (line_id uuid references {{schema}}.servicer_transaction_report_line({{key}}));
                insert into {{schema}}.legacy_evidence values ('{{lineId}}');
                """);
            var options = new DirectLendingOptions { ConnectionString = db.ConnectionString, Schema = schema };
            var runner = new DirectLendingMigrationRunner(options);
            await runner.EnsureMigratedAsync();
            await runner.EnsureMigratedAsync();

            var store = new PostgresDirectLendingStateStore(options);
            var line = (await store.GetServicerTransactionLinesAsync(batchId)).Single();
            line.ServicerTransactionLineId.Should().Be(lineId);
            line.GrossAmount.Should().Be(1000m);
            (await store.GetCashTransactionsAsync(loanId)).Should().ContainSingle(c => c.CashTransactionId == cashId && c.Amount == 1000m);
            (await store.GetPaymentAllocationsAsync(loanId)).Should().ContainSingle(a => a.CashTransactionId == cashId && a.AllocatedAmount == 900m);
            Func<Task> unlinked = () => new PostgresServicerStatementBatchStore(store).LoadAsync();
            await unlinked.Should().ThrowAsync<InvalidDataException>("legacy reports have not been reconciled");
            await AssertCutoverAsync(store, batchId, loanId, payloadHash);
            Func<Task> rewrite = () => SqlAsync(db,
                $"update {schema}.servicer_transaction_report_line set gross_amount = 0 where {key} = '{lineId:D}'");
            await rewrite.Should().ThrowAsync<PostgresException>().WithMessage("*immutable*");
            (await SqlAsync(db, $"""
                select count(*) from {schema}.legacy_evidence e
                join {schema}.servicer_transaction_report_line l on e.line_id = l.{key}
                """)).Should().Be(1L);
        }
    }

    [DirectLendingDatabaseFact]
    public async Task Existing006Intake_RequiresReconciliationAndIsNeverOverwritten()
    {
        await using var db = await OpenDatabaseAsync();
        var id = Guid.NewGuid();
        await SqlAsync(db, $$"""
            insert into {{db.Schema}}.servicer_statement_import_batch
                (servicer_statement_batch_id, statement_kind, servicer_name, statement_date, source_format, raw_payload_hash, status)
            values ('{{id}}', 'Remittance', 'Synthetic', '2026-11-30', 'csv', repeat('0', 64), 'Imported');
            insert into {{db.Schema}}.servicer_statement_import_row
                (servicer_statement_row_id, servicer_statement_batch_id, row_id, row_number, statement_kind, row_status, row_hash, raw_payload)
            values ('{{Guid.NewGuid()}}', '{{id}}', '1', 1, 'Remittance', 'Applied', repeat('1', 64), '{}');
            """);
        Func<Task> unlinked = () => new PostgresServicerStatementBatchStore(db.Store).LoadAsync();
        await unlinked.Should().ThrowAsync<InvalidDataException>().WithMessage("*historical SQL*");
        (await db.Store.LoadRemittanceStateAsync()).Version.Should().Be(0);
        (await SqlAsync(db, $"select count(*) from {db.Schema}.servicer_statement_import_row")).Should().Be(1L);
    }

    private static async Task AssertCutoverAsync(PostgresDirectLendingStateStore database, Guid batchId, Guid loanId, string hash)
    {
        // Pin v1 JSON independently of any properties later added to the current record types.
        var legacy = $$"""
            {"batches":[{"batch":{"batchId":"{{batchId}}","kind":"Remittance","servicerName":"Synthetic",
             "statementDate":"2026-11-30","sourceFormat":"csv","sourceFileName":null,
             "rawPayloadHash":"{{hash}}","rowCount":1,"mappedRowCount":1,"unmappedRowCount":0,
             "duplicateRowCount":0,"readyToApplyRowCount":1,"appliedRowCount":0,"status":"Imported",
             "rows":[{"rowId":"1","kind":"Remittance","rowNumber":1,"status":"ReadyToApply",
             "loanId":"{{loanId}}","securityId":null,"securitySymbol":null,"externalLoanReference":null,
             "servicerLoanNumber":null,"borrowerReference":null,"fundAccountId":null,"cashAccountId":null,
             "statementDate":"2026-11-30","effectiveDate":"2026-11-30","settlementDate":null,
             "principalOutstanding":null,"interestAccruedUnpaid":null,"feesAccruedUnpaid":null,
             "penaltyAccruedUnpaid":null,"commitmentAvailable":null,"grossAmount":1000,"principalAmount":null,
             "interestAmount":null,"feeAmount":null,"penaltyAmount":null,"currency":null,"externalRef":null,
             "rowHash":"{{hash}}","rawPayloadJson":"{}"}],"issues":[],"suggestedActions":[]},
             "applyAttempts":[{"rowId":"1","mode":"ApplyMixedPayment","startedAtUtc":"2026-12-01T01:00:00Z"}]}],
             "loanNumbers":[]}
            """;
        var digest = Sha256Digest.ComputeUtf8(legacy);
        var directory = Directory.CreateTempSubdirectory("remittance-v1-");
        var path = Path.Combine(directory.FullName, "servicer-statement-batches.json");
        try
        {
            await File.WriteAllTextAsync(path, legacy);
            var store = new PostgresServicerStatementBatchStore(database, directory.FullName);
            await store.MigrateLegacyAsync(digest);
            await new PostgresServicerStatementBatchStore(database, directory.FullName).MigrateLegacyAsync(digest);
            var state = await store.LoadAsync();
            state.Version.Should().Be(1);
            state.DatabaseCutoverSha256.Should().Be(digest);
            state.Batches.Single().Batch.BatchId.Should().Be(batchId);
            state.Batches.Single().ApplyAttempts.Single().Applied.Should().BeNull();
            (await File.ReadAllTextAsync(path + ".backup-" + digest)).Should().Be(legacy);
            using var file = new FileServicerStatementBatchStore(directory.FullName);
            Func<Task> downgrade = () => file.LoadAsync();
            await downgrade.Should().ThrowAsync<JsonException>();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
