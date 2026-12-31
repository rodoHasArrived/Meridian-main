using FluentAssertions;
using Meridian.Contracts.DirectLending;
using Meridian.Storage.DirectLending;
using Npgsql;

namespace Meridian.DirectLending.Tests;

/// <summary>Migration 015 removes five indexes that existed twice under different names.</summary>
[Trait("Category", "Integration")]
public sealed class DuplicateIndexMigrationTests
{
    [DirectLendingDatabaseFact]
    public async Task MigratedSchema_HasNoIndexTwice()
    {
        await using var db = await OpenDatabaseAsync();
        (await DuplicatesAsync(db)).Should().BeEmpty();
    }

    [DirectLendingDatabaseFact]
    public async Task Upgrade_DropsOnlyTheDuplicates_AndUniquenessStillHolds()
    {
        await using var db = await OpenDatabaseAsync();
        await InsertEventAsync(db, version: 1, position: 7);
        var expected = await IndexesAsync(db);
        // The state before 015: both names exist.
        await SqlAsync(db, $"""
            create unique index ix_loan_event_event_position on {db.Schema}.loan_event (event_position);
            create index ix_cash_transaction_loan on {db.Schema}.cash_transaction (loan_id, settlement_date desc);
            create unique index ux_cash_transaction_external_ref on {db.Schema}.cash_transaction (loan_id, external_ref, transaction_type) where external_ref is not null;
            create index ix_journal_entry_loan on {db.Schema}.journal_entry (loan_id, accounting_date desc);
            create index ix_outbox_message_pending on {db.Schema}.outbox_message (processed_at, visible_after) where processed_at is null;
            """);
        (await DuplicatesAsync(db)).Should().NotBeEmpty();

        await SqlAsync(db, $"delete from {db.Schema}.direct_lending_schema_migrations where filename = '015_duplicate_indexes.sql'");
        await new DirectLendingMigrationRunner(new DirectLendingOptions { ConnectionString = db.ConnectionString, Schema = db.Schema })
            .EnsureMigratedAsync();

        (await IndexesAsync(db)).Should().Be(expected);
        var samePosition = () => InsertEventAsync(db, version: 2, position: 7);
        (await samePosition.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("ux_loan_event_position");
    }

    private static Task<object?> InsertEventAsync(DirectLendingPostgresTestDatabase db, int version, long position)
        => SqlAsync(db, $$"""
            insert into {{db.Schema}}.loan_event (event_id, loan_id, aggregate_version, event_type, payload, event_position)
            values ('{{Guid.NewGuid()}}', '6f0f5f3e-6d0c-4a56-9b52-0f6f4c1f1a01', {{version}}, 'synthetic', '{}', {{position}})
            """);

    private static async Task<string> IndexesAsync(DirectLendingPostgresTestDatabase db)
        => (string)(await SqlAsync(db, $"select string_agg(indexdef, E'\n' order by indexname) from pg_indexes where schemaname = '{db.Schema}'"))!;

    /// <summary>
    /// Pairs on one table that differ in nothing but their name (and possibly uniqueness). The schema is read
    /// first: other tests drop theirs meanwhile, and a definition can then no longer be read.
    /// </summary>
    private static async Task<string> DuplicatesAsync(DirectLendingPostgresTestDatabase db)
        => (string)(await SqlAsync(db, $"""
            with own as materialized (select tablename, indexname, indexdef from pg_indexes where schemaname = '{db.Schema}')
            select coalesce(string_agg(a.indexname || '=' || b.indexname, ', '), '')
            from own a
            join own b on b.tablename = a.tablename and b.indexname > a.indexname
                and substring(b.indexdef from ' ON .*') = substring(a.indexdef from ' ON .*')
            """))!;

    private static async Task<DirectLendingPostgresTestDatabase> OpenDatabaseAsync()
        => await DirectLendingPostgresTestDatabase.CreateOrSkipAsync()
           ?? throw new InvalidOperationException("The database fact ran without a test database.");

    private static async Task<object?> SqlAsync(DirectLendingPostgresTestDatabase db, string sql)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
