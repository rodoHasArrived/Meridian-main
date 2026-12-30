using FluentAssertions;
using Npgsql;

namespace Meridian.DirectLending.Tests;

/// <summary>DL-31: loan balances are rebuilt from loan_event, so its rows must not change.</summary>
[Trait("Category", "Integration")]
public sealed class LoanEventGuardMigrationTests
{
    [DirectLendingDatabaseFact]
    public async Task LoanEvents_CanBeAdded_ButNotChangedOrRemoved()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync()
            ?? throw new InvalidOperationException("The database fact ran without a test database.");
        await ExecuteAsync(db, $$"""
            insert into {{db.Schema}}.loan_event (event_id, loan_id, aggregate_version, event_type, payload)
            values (gen_random_uuid(), gen_random_uuid(), 1, 'synthetic', '{}')
            """);

        foreach (var change in new[]
        {
            $"update {db.Schema}.loan_event set event_type = event_type",
            $"delete from {db.Schema}.loan_event",
            $"truncate {db.Schema}.loan_event cascade"
        })
        {
            var rewrite = () => ExecuteAsync(db, change);
            await rewrite.Should().ThrowAsync<PostgresException>(change).WithMessage("*append-only*");
        }
    }

    private static async Task ExecuteAsync(DirectLendingPostgresTestDatabase db, string sql)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
