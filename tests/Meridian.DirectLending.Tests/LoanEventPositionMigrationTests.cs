using FluentAssertions;
using Meridian.Contracts.DirectLending;
using Meridian.Storage.DirectLending;
using Npgsql;

namespace Meridian.DirectLending.Tests;

/// <summary>
/// Databases that held loan events before migration 005 numbered new events from 1 again, so every
/// new event collided with a stored one. Migration 014 moves the sequence past the stored events.
/// </summary>
[Trait("Category", "Integration")]
public sealed class LoanEventPositionMigrationTests
{
    private const string Receipts = "direct_lending_schema_migrations";
    private const string Repair = "014_loan_event_position_sequence.sql";

    [DirectLendingDatabaseFact]
    public async Task UpgradeFromBefore005WithEvents_AcceptsNewEventsAndKeepsStoredOnes()
    {
        await using var db = await OpenDatabaseAsync();
        var schema = db.CreateSchemaName("position");
        var scripts = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "DirectLending", "Migrations"), "*.sql")
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .TakeWhile(static path => string.CompareOrdinal(Path.GetFileName(path), "005") < 0)
            .ToList();
        scripts.Should().HaveCount(4);
        await SqlAsync(db, $"create schema {schema}; create table {schema}.{Receipts} (filename text primary key, checksum text, applied_at timestamptz not null default now())");
        foreach (var script in scripts)
        {
            await SqlAsync(db, (await File.ReadAllTextAsync(script)).Replace("__SCHEMA__", schema, StringComparison.Ordinal));
            await SqlAsync(db, $"insert into {schema}.{Receipts} (filename) values ('{Path.GetFileName(script)}')");
        }
        for (var version = 1; version <= 3; version++)
            await AppendEventAsync(db, schema, version, returnPosition: false);

        await Runner(db, schema).EnsureMigratedAsync();
        var stored = await PositionsAsync(db, schema);

        (await AppendEventAsync(db, schema, 4)).Should().Be(4L);
        (await AppendEventAsync(db, schema, 5)).Should().Be(5L);
        stored.Should().Be("1,2,3");
        (await PositionsAsync(db, schema)).Should().Be("1,2,3,4,5");
    }

    [DirectLendingDatabaseFact]
    public async Task RecognizedReceipts_UpgradeBoth005ScriptsBeforeIndexCleanup_AndRefuseUnknownDrift()
    {
        await using var db = await OpenDatabaseAsync();
        var schema = db.Schema;
        const string operations = "005_direct_lending_operations.sql";
        const string workflows = "005_direct_lending_workflows.sql";
        const string projections = "002_direct_lending_projections.sql";
        var runner = Runner(db, schema);
        var first = await AppendEventAsync(db, schema, 1);
        await SqlAsync(db, $"""
            delete from {schema}.{Receipts} where filename = '015_duplicate_indexes.sql';
            update {schema}.{Receipts} set checksum = case filename
                when '{operations}' then '3b0f464594e9417b1e32f70e53554edb6a5992bb2ef63d9d204a97c1dc93cb46'
                when '{workflows}' then '4cd2963e9351b5a5a8a60636ddb48e69bb47fadc121dadaac2b85f0bff71f269'
                when '{projections}' then '0056d3a93b49e218818a97eb8fb561c6908ed3ddef6e726f06e970cc83381111'
                else checksum end;
            """);
        var changed = await runner.InspectAsync();
        changed.ChangedScripts.Should().Equal(projections, operations, workflows);
        changed.ChangedScriptsBlockStartup.Should().BeFalse();
        await runner.EnsureMigratedAsync();
        await runner.EnsureMigratedAsync();
        (await runner.InspectAsync()).IsCurrent.Should().BeTrue();
        (await AppendEventAsync(db, schema, 2)).Should().BeGreaterThan(first);
        (await SqlAsync(db, $"""
            select to_regclass('{schema}.ix_cash_transaction_loan') is null
               and to_regclass('{schema}.ux_outbox_message_topic_message_key') is not null
            """)).Should().Be(true);
        var before = await PositionsAsync(db, schema);

        await SqlAsync(db, $"update {schema}.{Receipts} set checksum = repeat('0', 64) where filename = '{operations}'");
        (await runner.InspectAsync()).ChangedScriptsBlockStartup.Should().BeTrue();
        var start = () => runner.EnsureMigratedAsync();
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{operations}*has changed*new migration*");
        (await SqlAsync(db, $"select checksum from {schema}.{Receipts} where filename = '{operations}'"))
            .Should().Be(new string('0', 64));
        (await PositionsAsync(db, schema)).Should().Be(before);
    }

    [DirectLendingDatabaseFact]
    public async Task OperationsAfterIndexCleanup_IsRefusedBeforeAnyReplay()
    {
        await using var db = await OpenDatabaseAsync();
        var runner = Runner(db, db.Schema);
        const string name = "005_direct_lending_operations.sql";
        const string earlier = "3b0f464594e9417b1e32f70e53554edb6a5992bb2ef63d9d204a97c1dc93cb46";
        foreach (var mutation in new[] { $"update {db.Schema}.{Receipts} set checksum = '{earlier}'", $"delete from {db.Schema}.{Receipts}" })
        {
            await SqlAsync(db, $"{mutation} where filename = '{name}'");
            var inspection = await runner.InspectAsync();
            inspection.OrdinalRefusal.Should().Contain(name).And.Contain("015_duplicate_indexes.sql");
            var start = () => runner.EnsureMigratedAsync();
            await start.Should().ThrowAsync<InvalidOperationException>().WithMessage(inspection.OrdinalRefusal!);
            (await SqlAsync(db, $"select to_regclass('{db.Schema}.ix_cash_transaction_loan') is null")).Should().Be(true);
        }
    }

    [DirectLendingDatabaseFact]
    public async Task DatabaseAlreadyUpgradedAndFailing_IsRepaired()
    {
        await using var db = await OpenDatabaseAsync();
        for (var version = 1; version <= 3; version++)
            await AppendEventAsync(db, db.Schema, version);
        await SqlAsync(db, $"alter sequence {db.Schema}.loan_event_position_seq restart with 1; delete from {db.Schema}.{Receipts} where filename = '{Repair}'");
        var append = () => AppendEventAsync(db, db.Schema, 4);
        (await append.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);

        await Runner(db, db.Schema).EnsureMigratedAsync();

        (await append()).Should().Be(4L);
    }

    [DirectLendingDatabaseFact]
    public async Task HealthyDatabases_AreNotRenumbered()
    {
        await using var db = await OpenDatabaseAsync();
        (await AppendEventAsync(db, db.Schema, 1)).Should().Be(1L, "a new database still starts at 1");

        // A gap from a rolled-back insert is normal; the sequence must not move back into it.
        await SqlAsync(db, $"select setval('{db.Schema}.loan_event_position_seq', 100); delete from {db.Schema}.{Receipts} where filename = '{Repair}'");
        await Runner(db, db.Schema).EnsureMigratedAsync();
        await Runner(db, db.Schema).EnsureMigratedAsync();

        (await AppendEventAsync(db, db.Schema, 2)).Should().Be(101L);
    }

    private static DirectLendingMigrationRunner Runner(DirectLendingPostgresTestDatabase db, string schema)
        => new(new DirectLendingOptions { ConnectionString = db.ConnectionString, Schema = schema });

    private static async Task<long> AppendEventAsync(DirectLendingPostgresTestDatabase db, string schema, int version, bool returnPosition = true)
        => (long)(await SqlAsync(db, $$"""
            insert into {{schema}}.loan_event (event_id, loan_id, aggregate_version, event_type, payload)
            values ('{{Guid.NewGuid()}}', '6f0f5f3e-6d0c-4a56-9b52-0f6f4c1f1a01', {{version}}, 'synthetic', '{}')
            returning {{(returnPosition ? "event_position" : "0::bigint")}}
            """))!;

    private static async Task<string> PositionsAsync(DirectLendingPostgresTestDatabase db, string schema)
        => (string)(await SqlAsync(db, $"select string_agg(event_position::text, ',' order by aggregate_version) from {schema}.loan_event"))!;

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
