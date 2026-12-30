using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.Storage.FundAccounts;

public sealed partial class PostgresFundAccountStore
{
    // Bounds the arrays held for one command. A larger statement takes several commands in its transaction.
    internal const int StatementLinesPerCommand = 1_000;

    private async Task InsertCustodianPositionLinesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlyList<CustodianPositionLineDto> lines, CancellationToken ct)
    {
        foreach (var chunk in ChunkByIdentity(lines, static line => line.LineId))
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"""
                INSERT INTO {Qualified("custodian_position_line")}
                    (position_line_id, batch_id, account_id, as_of_date, security_identifier, identifier_type, quantity,
                     market_value, market_value_currency, cost_basis, accrued_income, settlement_pending, raw_payload)
                SELECT position_line_id, batch_id, account_id, as_of_date, security_identifier, identifier_type, quantity,
                       market_value, market_value_currency, cost_basis, accrued, false, raw_payload::jsonb
                FROM unnest(@position_line_id, @batch_id, @account_id, @as_of_date, @security_identifier, @identifier_type,
                            @quantity, @market_value, @market_value_currency, @cost_basis, @accrued, @raw_payload)
                  AS line(position_line_id, batch_id, account_id, as_of_date, security_identifier, identifier_type,
                          quantity, market_value, market_value_currency, cost_basis, accrued, raw_payload)
                ON CONFLICT (position_line_id) DO NOTHING
                """;
            AddColumn(cmd, "position_line_id", NpgsqlDbType.Uuid, chunk, static line => line.LineId);
            AddColumn(cmd, "batch_id", NpgsqlDbType.Uuid, chunk, static line => line.BatchId);
            AddColumn(cmd, "account_id", NpgsqlDbType.Uuid, chunk, static line => line.AccountId);
            AddColumn(cmd, "as_of_date", NpgsqlDbType.Date, chunk, static line => line.AsOfDate);
            AddColumn(cmd, "security_identifier", NpgsqlDbType.Text, chunk, static line => line.Identifier);
            AddColumn(cmd, "identifier_type", NpgsqlDbType.Text, chunk, static line => line.IdentifierType);
            AddColumn(cmd, "quantity", NpgsqlDbType.Numeric, chunk, static line => line.Quantity);
            AddColumn(cmd, "market_value", NpgsqlDbType.Numeric, chunk, static line => line.MarketValue);
            AddColumn(cmd, "market_value_currency", NpgsqlDbType.Text, chunk, static line => line.Currency);
            AddColumn(cmd, "cost_basis", NpgsqlDbType.Numeric, chunk, static line => line.CostBasis);
            AddColumn(cmd, "accrued", NpgsqlDbType.Numeric, chunk, static line => line.Bond?.AccruedInterest ?? line.AccruedInterest);
            AddColumn(cmd, "raw_payload", NpgsqlDbType.Text, chunk, static line => JsonSerializer.Serialize(new
            {
                securityName = line.SecurityName,
                assetClass = line.AssetClass,
                isShort = line.IsShort,
                securityId = line.SecurityId,
                bond = line.Bond,
                retainedLine = line
            }, JsonOpts));
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != chunk.Length)
                throw new InvalidOperationException("Custodian line identity is already retained by another batch.");
        }
    }

    private async Task UpsertBankStatementLinesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        BankStatementBatchDto batch, IReadOnlyList<BankStatementLineDto> lines, CancellationToken ct)
    {
        foreach (var chunk in ChunkByIdentity(lines, static line => line.LineId))
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"""
                INSERT INTO {Qualified("bank_statement_line")}
                    (statement_line_id, batch_id, account_id, statement_date, value_date,
                     amount, currency, transaction_type, description, external_reference, running_balance, line_sequence)
                SELECT * FROM unnest(@statement_line_id, @batch_id, @account_id, @statement_date, @value_date,
                     @amount, @currency, @transaction_type, @description, @external_reference, @running_balance, @line_sequence)
                ON CONFLICT (statement_line_id) DO UPDATE SET
                    batch_id = EXCLUDED.batch_id,
                    statement_date = EXCLUDED.statement_date,
                    value_date = EXCLUDED.value_date,
                    amount = EXCLUDED.amount,
                    currency = EXCLUDED.currency,
                    transaction_type = EXCLUDED.transaction_type,
                    description = EXCLUDED.description,
                    external_reference = EXCLUDED.external_reference,
                    running_balance = EXCLUDED.running_balance,
                    line_sequence = CASE WHEN @transaction_feed THEN EXCLUDED.line_sequence
                        ELSE COALESCE(bank_statement_line.line_sequence, EXCLUDED.line_sequence) END
                WHERE bank_statement_line.account_id = EXCLUDED.account_id
                  AND (
                  -- A transaction feed's later delivery of a transaction supersedes the earlier one.
                  @transaction_feed AND EXISTS (
                      SELECT 1 FROM {Qualified("bank_statement_batch")} retained
                      WHERE retained.batch_id = bank_statement_line.batch_id AND retained.transaction_feed
                        AND retained.bank_name = @source AND (retained.feed_delivery IS NULL OR @tracked))
                  OR bank_statement_line.batch_id = EXCLUDED.batch_id
                  AND bank_statement_line.statement_date = EXCLUDED.statement_date
                  AND bank_statement_line.value_date = EXCLUDED.value_date
                  AND bank_statement_line.amount = EXCLUDED.amount
                  AND bank_statement_line.currency = EXCLUDED.currency
                  AND bank_statement_line.transaction_type = EXCLUDED.transaction_type
                  AND bank_statement_line.description = EXCLUDED.description
                  AND bank_statement_line.external_reference IS NOT DISTINCT FROM EXCLUDED.external_reference
                  AND bank_statement_line.running_balance IS NOT DISTINCT FROM EXCLUDED.running_balance
                  AND (bank_statement_line.line_sequence IS NULL
                       OR bank_statement_line.line_sequence IS NOT DISTINCT FROM EXCLUDED.line_sequence))
                """;
            cmd.Parameters.AddWithValue("source", batch.BankName);
            cmd.Parameters.AddWithValue("tracked", batch.FeedDelivery is not null);
            cmd.Parameters.AddWithValue("transaction_feed", batch.IsTransactionFeed ?? false);
            AddColumn(cmd, "statement_line_id", NpgsqlDbType.Uuid, chunk, static line => line.LineId);
            AddColumn(cmd, "batch_id", NpgsqlDbType.Uuid, chunk, static line => line.BatchId);
            AddColumn(cmd, "account_id", NpgsqlDbType.Uuid, chunk, static line => line.AccountId);
            AddColumn(cmd, "statement_date", NpgsqlDbType.Date, chunk, static line => line.TransactionDate);
            AddColumn(cmd, "value_date", NpgsqlDbType.Date, chunk, static line => line.ValueDate);
            AddColumn(cmd, "amount", NpgsqlDbType.Numeric, chunk, static line => line.Amount);
            AddColumn(cmd, "currency", NpgsqlDbType.Text, chunk, static line => line.Currency);
            AddColumn(cmd, "transaction_type", NpgsqlDbType.Text, chunk, static line => line.TransactionType);
            AddColumn(cmd, "description", NpgsqlDbType.Text, chunk, static line => line.Description);
            AddColumn(cmd, "external_reference", NpgsqlDbType.Text, chunk, static line => line.Reference);
            AddColumn(cmd, "running_balance", NpgsqlDbType.Numeric, chunk, static line => line.ClosingBalance);
            AddColumn(cmd, "line_sequence", NpgsqlDbType.Integer, chunk, static line => line.LineSequence);
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != chunk.Length)
                throw new InvalidOperationException("A retained bank statement line cannot change; use a new statement revision.");
        }
    }

    // One command cannot update a row twice, so a repeated identity starts the next command and is
    // compared with the row its first occurrence stored, as it was when every line had its own command.
    internal static IEnumerable<TLine[]> ChunkByIdentity<TLine>(IReadOnlyList<TLine> lines, Func<TLine, Guid> identity)
    {
        var chunk = new List<TLine>(Math.Min(lines.Count, StatementLinesPerCommand));
        var identities = new HashSet<Guid>();
        foreach (var line in lines)
        {
            if (chunk.Count == StatementLinesPerCommand || identities.Contains(identity(line)))
            {
                yield return chunk.ToArray();
                chunk.Clear();
                identities.Clear();
            }
            chunk.Add(line);
            identities.Add(identity(line));
        }
        if (chunk.Count > 0)
            yield return chunk.ToArray();
    }

    private static void AddColumn<TLine, TValue>(NpgsqlCommand command, string name, NpgsqlDbType type,
        TLine[] lines, Func<TLine, TValue> value) =>
        command.Parameters.AddWithValue(name, NpgsqlDbType.Array | type, Array.ConvertAll(lines, line => value(line)));
}
