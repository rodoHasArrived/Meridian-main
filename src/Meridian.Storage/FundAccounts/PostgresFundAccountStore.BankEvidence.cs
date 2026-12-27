using Meridian.Contracts.FundStructure;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.Storage.FundAccounts;

public sealed partial class PostgresFundAccountStore
{
    private const string BankStatementLineColumns = """
        l.statement_line_id, l.batch_id, l.account_id, l.statement_date, l.value_date,
        l.amount, l.currency, l.transaction_type, l.description, l.external_reference, l.running_balance,
        l.line_sequence, b.statement_revision, b.statement_date AS statement_as_of_date, b.transaction_feed
        """;

    private string BankStatementLineSource => $"""
        FROM {Qualified("bank_statement_line")} l
        JOIN {Qualified("bank_statement_batch")} b ON b.batch_id = l.batch_id AND b.account_id = l.account_id
        """;

    public async Task<BankStatementEvidence> GetBankStatementEvidenceAsync(
        Guid accountId, BankStatementEvidenceScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(connection, transaction: null, accountId, ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.Parameters.AddWithValue("account_id", accountId);
        var latest = scope is BankStatementEvidenceScope.Latest;
        var (picks, feeds) = SelectStatementHeaders(scope, cmd);
        // Header dates are chosen first, then every revision under each date is read whole.
        cmd.CommandText = $"""
            WITH headers AS MATERIALIZED (
                SELECT b.batch_id, b.statement_date, b.transaction_feed
                FROM {Qualified("bank_statement_batch")} b
                WHERE b.account_id = @account_id
            ), picked AS MATERIALIZED (
                {picks}
            )
            SELECT {BankStatementLineColumns},
                   {(latest ? $"(SELECT count(*) {BankStatementLineSource} WHERE l.account_id = @account_id)" : "NULL::bigint")} AS retained_lines
            {BankStatementLineSource}
            JOIN picked ON picked.batch_id = l.batch_id
            WHERE l.account_id = @account_id
            {feeds}
            ORDER BY statement_date DESC, statement_as_of_date DESC, statement_revision DESC, line_sequence
            """;
        long? retained = latest ? 0 : null;
        var lines = await ReadBankStatementRowsAsync(cmd, ct, reader =>
        {
            if (latest)
                retained = reader.GetInt64(reader.GetOrdinal("retained_lines"));
        }).ConfigureAwait(false);
        return new(lines, retained is { } count ? checked((int)count) : null);
    }

    // The headers to read whole, and the feed lines to read one by one. Feed rows never replace each other, so
    // only the rows in the window matter; a statement matters when it holds, or could cover, one of those days.
    private (string Picks, string Feeds) SelectStatementHeaders(BankStatementEvidenceScope scope, NpgsqlCommand cmd)
    {
        const string KnownStatement = "NOT h.transaction_feed AND h.statement_date <= @statements_through";
        void Date(string name, DateOnly? value) =>
            cmd.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Date) { Value = (object?)value ?? DBNull.Value });
        // The newest header with a line that qualifies. A header without lines is not evidence.
        string NewestDate(string header, string line = "true") => $"""
            SELECT h.statement_date FROM headers h
            WHERE {header} AND EXISTS (
                SELECT FROM {Qualified("bank_statement_line")} l
                WHERE l.batch_id = h.batch_id AND l.account_id = @account_id AND {line})
            ORDER BY h.statement_date DESC LIMIT 1
            """;
        string DatesHolding(string condition) => $"""
            SELECT h.statement_date FROM headers h
            JOIN {Qualified("bank_statement_line")} l ON l.batch_id = h.batch_id
            WHERE NOT h.transaction_feed AND l.account_id = @account_id AND {condition}
            """;
        string FeedRows(string column) => $"""
            UNION ALL
            SELECT {BankStatementLineColumns}, NULL::bigint
            {BankStatementLineSource}
            WHERE l.account_id = @account_id AND b.transaction_feed AND l.{column} BETWEEN @from_date AND @to_date
            """;

        switch (scope)
        {
            case BankStatementEvidenceScope.Latest:
                return ($"""
                    SELECT batch_id FROM headers
                    WHERE statement_date = ({NewestDate("true")})
                       OR NOT transaction_feed AND statement_date = ({NewestDate("NOT h.transaction_feed")})
                    """, "");
            case BankStatementEvidenceScope.Review review:
                Date("observed_on", review.ObservedOn);
                Date("statements_through", review.Through);
                cmd.Parameters.AddWithValue("currency", review.Currency);
                return ($"""
                    SELECT batch_id FROM headers
                    WHERE NOT transaction_feed AND statement_date <= @statements_through
                      AND (statement_date = @observed_on OR statement_date = (
                          {NewestDate(KnownStatement, """lower(l.currency COLLATE "C") = lower(@currency COLLATE "C")""")}))
                    """, "");
            case BankStatementEvidenceScope.Booked booked:
                Date("from_date", booked.From);
                Date("to_date", booked.Through);
                return ($"""
                    SELECT batch_id FROM headers
                    WHERE NOT transaction_feed AND (statement_date >= @from_date
                       OR statement_date IN ({DatesHolding("l.statement_date BETWEEN @from_date AND @to_date")}))
                    """, FeedRows("statement_date"));
            case BankStatementEvidenceScope.Valued valued:
                Date("from_date", valued.From);
                Date("to_date", valued.Through);
                Date("statements_through", valued.StatementsThrough);
                // A statement covers a feed row by the day it was booked, which can be before its value date.
                return ($"""
                    SELECT batch_id FROM headers
                    WHERE NOT transaction_feed AND statement_date <= @statements_through
                      AND (statement_date = ({NewestDate(KnownStatement)})
                        OR statement_date IN ({DatesHolding("l.value_date BETWEEN @from_date AND @to_date")})
                        OR statement_date >= (
                            SELECT min(l.statement_date) FROM headers h
                            JOIN {Qualified("bank_statement_line")} l ON l.batch_id = h.batch_id
                            WHERE h.transaction_feed AND l.account_id = @account_id
                              AND l.value_date BETWEEN @from_date AND @to_date))
                    """, FeedRows("value_date"));
            default:
                throw new ArgumentOutOfRangeException(nameof(scope));
        }
    }

    private static async Task<IReadOnlyList<BankStatementLineDto>> ReadBankStatementRowsAsync(
        NpgsqlCommand cmd, CancellationToken ct, Action<NpgsqlDataReader>? onRow = null)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var results = new List<BankStatementLineDto>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            onRow?.Invoke(reader);
            results.Add(new BankStatementLineDto(
                LineId: reader.GetGuid(reader.GetOrdinal("statement_line_id")),
                BatchId: reader.GetGuid(reader.GetOrdinal("batch_id")),
                AccountId: reader.GetGuid(reader.GetOrdinal("account_id")),
                TransactionDate: reader.GetFieldValue<DateOnly>(reader.GetOrdinal("statement_date")),
                ValueDate: reader.GetFieldValue<DateOnly>(reader.GetOrdinal("value_date")),
                Amount: reader.GetDecimal(reader.GetOrdinal("amount")),
                Currency: reader.GetString(reader.GetOrdinal("currency")),
                TransactionType: reader.GetString(reader.GetOrdinal("transaction_type")),
                Description: reader.GetString(reader.GetOrdinal("description")),
                Reference: reader.IsDBNull(reader.GetOrdinal("external_reference")) ? null : reader.GetString(reader.GetOrdinal("external_reference")),
                ClosingBalance: reader.IsDBNull(reader.GetOrdinal("running_balance")) ? null : reader.GetDecimal(reader.GetOrdinal("running_balance")),
                LineSequence: reader.IsDBNull(reader.GetOrdinal("line_sequence")) ? null : reader.GetInt32(reader.GetOrdinal("line_sequence")),
                StatementRevision: reader.GetInt32(reader.GetOrdinal("statement_revision")),
                StatementAsOfDate: reader.GetFieldValue<DateOnly>(reader.GetOrdinal("statement_as_of_date")),
                IsTransactionFeed: reader.GetBoolean(reader.GetOrdinal("transaction_feed")) ? true : null));
        }
        return results;
    }
}
