using FluentAssertions;
using Meridian.Contracts.DirectLending;
using Meridian.Storage.DirectLending;
using Npgsql;

namespace Meridian.DirectLending.Tests;

/// <summary>DL-33: a misspelt status or currency was stored, and failed only when the loan was read.</summary>
[Trait("Category", "Integration")]
public sealed class LendingCodeCheckMigrationTests
{
    private const string Script = "017_lending_code_checks.sql";

    private static readonly (string Table, string Column, Type Codes)[] Checks =
    [
        ("loan_contract", "status", typeof(LoanStatus)),
        ("loan_contract", "base_currency", typeof(CurrencyCode)),
        ("loan_terms_version", "base_currency", typeof(CurrencyCode)),
        ("loan_servicing_projection", "status", typeof(LoanStatus)),
        ("projected_cash_flow", "currency", typeof(CurrencyCode)),
        ("projection_run", "status", typeof(ProjectionRunStatus)),
        ("journal_entry", "status", typeof(JournalEntryStatus)),
        ("journal_line", "currency", typeof(CurrencyCode)),
    ];

    [DirectLendingDatabaseFact]
    public async Task Checks_AllowExactlyTheNamesTheCodeWrites()
    {
        await using var db = await OpenDatabaseAsync();
        foreach (var (table, column, codes) in Checks)
        {
            var definition = await ScalarAsync(db, $"""
                select pg_get_constraintdef(oid) from pg_constraint
                where conrelid = '{db.Schema}.{table}'::regclass and conname = 'ck_{table}_{column}_code' and convalidated
                """);

            System.Text.RegularExpressions.Regex.Matches(definition, "'([^']*)'").Select(static match => match.Groups[1].Value)
                .Should().BeEquivalentTo(Enum.GetNames(codes), $"{table}.{column} is written from {codes.Name}");
        }
    }

    [DirectLendingDatabaseFact]
    public async Task Upgrade_KeepsAnUnknownStoredValue_AndRefusesNewOnes()
    {
        await using var db = await OpenDatabaseAsync();
        await ScalarAsync(db, $"""
            alter table {db.Schema}.journal_line drop constraint ck_journal_line_currency_code;
            alter table {db.Schema}.journal_line disable trigger all;
            insert into {db.Schema}.journal_line (journal_line_id, journal_entry_id, line_no, account_code, debit_amount, credit_amount, currency)
            values (gen_random_uuid(), gen_random_uuid(), 1, 'cash', 1, 0, 'usd');
            alter table {db.Schema}.journal_line enable trigger all;
            """);
        foreach (var (table, column, _) in Checks.Where(static check => check.Table != "journal_line"))
            await ScalarAsync(db, $"alter table {db.Schema}.{table} drop constraint ck_{table}_{column}_code");
        await ScalarAsync(db, $"delete from {db.Schema}.direct_lending_schema_migrations where filename = '{Script}'");

        await new DirectLendingMigrationRunner(new DirectLendingOptions { ConnectionString = db.ConnectionString, Schema = db.Schema })
            .EnsureMigratedAsync();

        (await ScalarAsync(db, $"select string_agg(currency, ',') from {db.Schema}.journal_line")).Should().Be("usd");
        (await ScalarAsync(db, "select count(*)::text from pg_constraint where conname like 'ck_%_code' and convalidated "
            + $"and connamespace = '{db.Schema}'::regnamespace")).Should().Be("7");
        var misspelt = () => ScalarAsync(db, $"""
            insert into {db.Schema}.journal_line (journal_line_id, journal_entry_id, line_no, account_code, debit_amount, credit_amount, currency)
            values (gen_random_uuid(), gen_random_uuid(), 2, 'cash', 1, 0, 'usd')
            """);
        (await misspelt.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    private static async Task<DirectLendingPostgresTestDatabase> OpenDatabaseAsync()
        => await DirectLendingPostgresTestDatabase.CreateOrSkipAsync()
            ?? throw new InvalidOperationException("The database fact ran without a test database.");

    private static async Task<string> ScalarAsync(DirectLendingPostgresTestDatabase db, string sql)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync() as string ?? string.Empty;
    }
}
