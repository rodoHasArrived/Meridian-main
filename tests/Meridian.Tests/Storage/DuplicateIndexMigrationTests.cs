using FluentAssertions;
using Meridian.Storage.Reporting;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.SecurityMaster;
using Meridian.Tests.Storage.Reporting;
using Npgsql;

namespace Meridian.Tests.Storage;

/// <summary>
/// An index with the same columns, order and filter as another on its table only slows writes down.
/// Each schema is checked after its migrations, and the drops are checked against the state an
/// existing database is in: they must remove the duplicates and nothing else.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DuplicateIndexMigrationTests
{
    [LedgerDatabaseFact]
    public async Task Ledger()
    {
        await using var db = await LedgerPostgresTestDatabase.CreateAsync();
        await AssertDropsOnlyDuplicatesAsync(db.Options.ConnectionString, db.Options.SchemaName, "Ledger", "V_ledger_097__duplicate_index.sql",
            "create index ix_legacy_intercompany_attribution_scope on __SCHEMA__.legacy_intercompany_attributions (tenant_id, ledger_book_id, journal_entry_id, line_id, revision)");
    }

    [ReportingDatabaseFact]
    public async Task Reporting()
    {
        var fixture = new ReportingGovernanceDatabaseFixture();
        await fixture.InitializeAsync();
        try
        {
            await AssertDropsOnlyDuplicatesAsync(fixture.Options.ConnectionString, fixture.Options.Schema, "Reporting", "014_duplicate_indexes.sql",
                "create index ix_reporting_artifact_catalog_package on __SCHEMA__.reporting_artifact_catalog (tenant_id, package_id, artifact_id)",
                "create index ix_reporting_governed_runs_series on __SCHEMA__.reporting_governed_runs (tenant_id, series_id, revision)");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [SecurityMasterDatabaseFact]
    public async Task SecurityMaster()
    {
        var fixture = new SecurityMasterDatabaseFixture();
        await fixture.InitializeAsync();
        try
        {
            await AssertDropsOnlyDuplicatesAsync(fixture.Options.ConnectionString, fixture.Options.Schema, "SecurityMaster", "082_duplicate_indexes.sql",
                "create index ix_security_events_security_id_sequence on __SCHEMA__.security_events (security_id, stream_version)",
                "create index ix_corporate_actions_supersedes on __SCHEMA__.corporate_actions (supersedes_corp_act_id) where supersedes_corp_act_id is not null");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task AssertDropsOnlyDuplicatesAsync(
        string connectionString, string schema, string migrationFolder, string migrationFile, params string[] removedDefinitions)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        // The schema is read first: other tests drop theirs meanwhile, and a definition can then no longer be read.
        var duplicates = $"""
            with own as materialized (select tablename, indexname, indexdef from pg_indexes where schemaname = '{schema}')
            select coalesce(string_agg(a.indexname || '=' || b.indexname, ', '), '')
            from own a
            join own b on b.tablename = a.tablename and b.indexname > a.indexname
                and substring(b.indexdef from ' ON .*') = substring(a.indexdef from ' ON .*')
            """;
        var definitions = $"""
            select string_agg(indexdef, E'\n' order by indexname) || (
                select string_agg(pg_get_constraintdef(c.oid), E'\n' order by c.conname, c.conrelid)
                from pg_constraint c join pg_namespace n on n.oid = c.connamespace where n.nspname = '{schema}')
            from pg_indexes where schemaname = '{schema}'
            """;
        (await SqlAsync(duplicates)).Should().BeEmpty("a migrated schema has no index twice");
        var expected = await SqlAsync(definitions);

        foreach (var definition in removedDefinitions)
            await SqlAsync(definition.Replace("__SCHEMA__", schema, StringComparison.Ordinal));
        (await SqlAsync(duplicates))!.Split(", ").Should().HaveSameCount(removedDefinitions);

        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, migrationFolder, "Migrations", migrationFile));
        await SqlAsync(script.Replace("__SCHEMA__", schema, StringComparison.Ordinal));
        (await SqlAsync(definitions)).Should().Be(expected);

        async Task<string?> SqlAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            return await command.ExecuteScalarAsync() as string;
        }
    }
}
