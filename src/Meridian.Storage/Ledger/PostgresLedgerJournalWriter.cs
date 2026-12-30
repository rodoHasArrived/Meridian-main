using System.Text.Json;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Npgsql;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Inserts a validated header and its ordered legs on the caller's transaction.
/// Separate calls keep identity conflict handling scoped to the header insert.
/// </summary>
internal sealed class PostgresLedgerJournalWriter(Func<string, string> qualify, JsonSerializerOptions jsonOptions)
{
    internal async Task InsertJournalEntryAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerJournalEntryWrite entry,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {qualify("journal_entries")} (
                journal_entry_id,
                aggregate_id,
                period_id,
                command_id,
                correlation_id,
                accounting_basis,
                accounting_policy_id,
                accounting_policy_version,
                rule_id,
                rule_version,
                source_event_id,
                source_journal_entry_id,
                posting_kind,
                adjustment_approval_metadata,
                occurred_at,
                description,
                metadata)
            values (
                @journal_entry_id,
                @aggregate_id,
                @period_id,
                @command_id,
                @correlation_id,
                @accounting_basis,
                @accounting_policy_id,
                @accounting_policy_version,
                @rule_id,
                @rule_version,
                @source_event_id,
                @source_journal_entry_id,
                @posting_kind,
                cast(@adjustment_approval_metadata as jsonb),
                @occurred_at,
                @description,
                cast(@metadata as jsonb));
            """;
        command.Parameters.AddWithValue("journal_entry_id", entry.Entry.JournalEntryId);
        command.Parameters.AddWithValue("aggregate_id", entry.AggregateId);
        command.Parameters.AddWithValue("period_id", entry.PeriodId);
        command.Parameters.AddWithValue("command_id", (object?)entry.CommandId ?? DBNull.Value);
        command.Parameters.AddWithValue("correlation_id", (object?)entry.CorrelationId ?? DBNull.Value);
        command.Parameters.AddWithValue("accounting_basis", entry.AccountingBasis.ToString());
        command.Parameters.AddWithValue("accounting_policy_id", LedgerPersistenceValues.RequireLineageText(entry.AccountingPolicyId, nameof(entry.AccountingPolicyId)));
        command.Parameters.AddWithValue("accounting_policy_version", LedgerPersistenceValues.RequireLineageText(entry.AccountingPolicyVersion, nameof(entry.AccountingPolicyVersion)));
        command.Parameters.AddWithValue("rule_id", (object?)NormalizeOptional(entry.RuleId) ?? DBNull.Value);
        command.Parameters.AddWithValue("rule_version", (object?)NormalizeOptional(entry.RuleVersion) ?? DBNull.Value);
        command.Parameters.AddWithValue("source_event_id", (object?)entry.SourceEventId ?? DBNull.Value);
        command.Parameters.AddWithValue("source_journal_entry_id", (object?)entry.SourceJournalEntryId ?? DBNull.Value);
        command.Parameters.AddWithValue("posting_kind", entry.PostingKind.ToString());
        command.Parameters.AddWithValue("adjustment_approval_metadata", SerializeAdjustmentApproval(entry.AdjustmentApproval));
        command.Parameters.AddWithValue("occurred_at", entry.Entry.Timestamp.UtcDateTime);
        command.Parameters.AddWithValue("description", entry.Entry.Description);
        command.Parameters.AddWithValue("metadata", JsonSerializer.Serialize(entry.Entry.Metadata.Normalize(), jsonOptions));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal async Task InsertJournalLegsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerJournalEntryWrite entry,
        CancellationToken ct)
    {
        // One round trip per 500 lines instead of one per line; the statements are unchanged.
        await using var batch = new NpgsqlBatch(connection, transaction);
        for (var i = 0; i < entry.Entry.Lines.Count; i++)
        {
            var leg = entry.Entry.Lines[i];
            var command = new NpgsqlBatchCommand();
            command.CommandText =
                $"""
                insert into {qualify("journal_legs")} (
                    entry_id,
                    journal_entry_id,
                    line_no,
                    aggregate_id,
                    period_id,
                    command_id,
                    correlation_id,
                    accounting_basis,
                    accounting_policy_id,
                    accounting_policy_version,
                    rule_id,
                    rule_version,
                    source_event_id,
                    source_journal_entry_id,
                    posting_kind,
                    adjustment_approval_metadata,
                    occurred_at,
                    account_name,
                    account_type,
                    symbol,
                    financial_account_id,
                    debit,
                    credit,
                    description,
                    dimensions,
                    transaction_currency,
                    functional_currency,
                    transaction_debit,
                    transaction_credit,
                    fx_rate_to_functional,
                    memo,
                    chart_account,
                    account_security_id)
                values (
                    @entry_id,
                    @journal_entry_id,
                    @line_no,
                    @aggregate_id,
                    @period_id,
                    @command_id,
                    @correlation_id,
                    @accounting_basis,
                    @accounting_policy_id,
                    @accounting_policy_version,
                    @rule_id,
                    @rule_version,
                    @source_event_id,
                    @source_journal_entry_id,
                    @posting_kind,
                    cast(@adjustment_approval_metadata as jsonb),
                    @occurred_at,
                    @account_name,
                    @account_type,
                    @symbol,
                    @financial_account_id,
                    @debit,
                    @credit,
                    @description,
                    cast(@dimensions as jsonb),
                    @transaction_currency,
                    @functional_currency,
                    @transaction_debit,
                    @transaction_credit,
                    @fx_rate_to_functional,
                    @memo,
                    cast(@chart_account as jsonb),
                    @account_security_id);
                """;
            command.Parameters.AddWithValue("entry_id", leg.EntryId);
            command.Parameters.AddWithValue("journal_entry_id", leg.JournalEntryId);
            command.Parameters.AddWithValue("line_no", i + 1);
            command.Parameters.AddWithValue("aggregate_id", entry.AggregateId);
            command.Parameters.AddWithValue("period_id", entry.PeriodId);
            command.Parameters.AddWithValue("command_id", (object?)entry.CommandId ?? DBNull.Value);
            command.Parameters.AddWithValue("correlation_id", (object?)entry.CorrelationId ?? DBNull.Value);
            command.Parameters.AddWithValue("accounting_basis", entry.AccountingBasis.ToString());
            command.Parameters.AddWithValue("accounting_policy_id", LedgerPersistenceValues.RequireLineageText(entry.AccountingPolicyId, nameof(entry.AccountingPolicyId)));
            command.Parameters.AddWithValue("accounting_policy_version", LedgerPersistenceValues.RequireLineageText(entry.AccountingPolicyVersion, nameof(entry.AccountingPolicyVersion)));
            command.Parameters.AddWithValue("rule_id", (object?)NormalizeOptional(entry.RuleId) ?? DBNull.Value);
            command.Parameters.AddWithValue("rule_version", (object?)NormalizeOptional(entry.RuleVersion) ?? DBNull.Value);
            command.Parameters.AddWithValue("source_event_id", (object?)entry.SourceEventId ?? DBNull.Value);
            command.Parameters.AddWithValue("source_journal_entry_id", (object?)entry.SourceJournalEntryId ?? DBNull.Value);
            command.Parameters.AddWithValue("posting_kind", entry.PostingKind.ToString());
            command.Parameters.AddWithValue("adjustment_approval_metadata", SerializeAdjustmentApproval(entry.AdjustmentApproval));
            command.Parameters.AddWithValue("occurred_at", leg.Timestamp.UtcDateTime);
            command.Parameters.AddWithValue("account_name", leg.Account.Name);
            command.Parameters.AddWithValue("account_type", leg.Account.AccountType.ToString());
            command.Parameters.AddWithValue("symbol", (object?)leg.Account.Symbol ?? DBNull.Value);
            command.Parameters.AddWithValue("financial_account_id", (object?)leg.Account.FinancialAccountId ?? DBNull.Value);
            LedgerPersistenceValues.AddAccountSecurityIdParameter(command.Parameters, leg.Account);
            command.Parameters.AddWithValue("debit", leg.Debit);
            command.Parameters.AddWithValue("credit", leg.Credit);
            command.Parameters.AddWithValue("description", leg.Description);
            command.Parameters.AddWithValue("dimensions", SerializeLineDimensions(leg.Dimensions));
            command.Parameters.AddWithValue("transaction_currency", (object?)leg.Currency?.TransactionCurrency ?? DBNull.Value);
            command.Parameters.AddWithValue("functional_currency", (object?)leg.Currency?.FunctionalCurrency ?? DBNull.Value);
            command.Parameters.AddWithValue("transaction_debit", (object?)leg.Currency?.TransactionDebit ?? DBNull.Value);
            command.Parameters.AddWithValue("transaction_credit", (object?)leg.Currency?.TransactionCredit ?? DBNull.Value);
            command.Parameters.AddWithValue("fx_rate_to_functional", (object?)leg.Currency?.FxRateToFunctional ?? DBNull.Value);
            command.Parameters.AddWithValue("memo", (object?)leg.Memo ?? DBNull.Value);
            command.Parameters.AddWithValue("chart_account", leg.ChartAccount is { } chartAccount
                ? JsonSerializer.Serialize(chartAccount, jsonOptions)
                : (object)DBNull.Value);
            batch.BatchCommands.Add(command);
            if (batch.BatchCommands.Count == 500 || i == entry.Entry.Lines.Count - 1)
            {
                await batch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                batch.BatchCommands.Clear();
            }
        }
    }

    private object SerializeAdjustmentApproval(LedgerAdjustmentApprovalMetadataDto? approval)
        => approval is null ? DBNull.Value : JsonSerializer.Serialize(approval, jsonOptions);

    private object SerializeLineDimensions(LedgerLineDimensionSet? dimensions)
    {
        var canonical = LedgerPersistenceValues.CanonicalizeLineDimensions(dimensions);
        return canonical is null ? DBNull.Value : JsonSerializer.Serialize(canonical, jsonOptions);
    }
}
