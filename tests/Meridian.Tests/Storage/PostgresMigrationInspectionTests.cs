using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Migrations;
using Meridian.TestSupport;
using Npgsql;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// <see cref="PostgresMigrationRunner.InspectAsync"/> against a real database: it reports what the
/// governed startup path would apply, and it never creates a schema, records a migration, or runs
/// a script while doing so.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresMigrationInspectionTests
{
    private const string ConnectionVariable = "MERIDIAN_LEDGER_CONNECTION_STRING";

    [LedgerDatabaseFact]
    public async Task Inspect_ReportsPendingChangedAndUnknownScripts_WithoutChangingTheDatabase()
    {
        await using var server = await PostgresTestServer.CreateAsync(ConnectionVariable);
        var schema = server.CreateSchemaName("inspect");
        var relative = $"inspection-fixture-{Guid.NewGuid():N}";
        var directory = Path.Combine(AppContext.BaseDirectory, relative);
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "001_create.sql"), "create table __SCHEMA__.widgets (id integer);\n");
            await File.WriteAllTextAsync(Path.Combine(directory, "002_add.sql"), "alter table __SCHEMA__.widgets add column name text;\n");
            var runner = Runner(server.ConnectionString, schema, relative);

            // A database never migrated for this feature: everything pending, nothing created.
            var fresh = await runner.InspectAsync();
            fresh.LedgerExists.Should().BeFalse();
            fresh.PendingScripts.Should().Equal("001_create.sql", "002_add.sql");
            (await ScalarAsync(server.ConnectionString, $"select count(*) from information_schema.schemata where schema_name = '{schema}'"))
                .Should().Be(0L, "inspection must not create the schema");

            await runner.EnsureMigratedAsync();
            (await runner.InspectAsync()).IsCurrent.Should().BeTrue();

            // A newer build ships a third script and edits an applied one.
            await File.WriteAllTextAsync(Path.Combine(directory, "003_more.sql"), "alter table __SCHEMA__.widgets add column size integer;\n");
            await File.WriteAllTextAsync(Path.Combine(directory, "002_add.sql"), "alter table __SCHEMA__.widgets add column label text;\n");
            // And the database carries a migration this build does not ship.
            await ExecuteAsync(server.ConnectionString, $"insert into {schema}.schema_migrations (filename, checksum) values ('009_newer.sql', 'x');");
            var ledgerBefore = await ScalarAsync(server.ConnectionString, $"select count(*) from {schema}.schema_migrations");

            var drifted = await runner.InspectAsync();

            drifted.PendingScripts.Should().Equal("003_more.sql");
            drifted.ChangedScripts.Should().Equal("002_add.sql");
            drifted.ChangedScriptsBlockStartup.Should().BeTrue();
            drifted.ScriptsUnknownToThisVersion.Should().Equal("009_newer.sql");
            (await ScalarAsync(server.ConnectionString, $"select count(*) from {schema}.schema_migrations")).Should().Be(ledgerBefore);
            (await ScalarAsync(server.ConnectionString,
                    $"select count(*) from information_schema.columns where table_schema = '{schema}' and table_name = 'widgets' and column_name in ('size', 'label')"))
                .Should().Be(0L, "inspection must not run any script");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [LedgerDatabaseFact]
    public async Task EarlierReceipt_OnlyPermitsTheReviewedReplacementForThatFile()
    {
        await using var server = await PostgresTestServer.CreateAsync(ConnectionVariable);
        var schema = server.CreateSchemaName("upgrade");
        var relative = $"upgrade-fixture-{Guid.NewGuid():N}";
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, relative));
        const string name = "001_widgets.sql";
        const string bundled = "create table __SCHEMA__.widgets (id integer);\n";
        var earlier = Sha256Digest.ComputeUtf8("select 1;");
        var current = Sha256Digest.ComputeUtf8(bundled);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, name), bundled);
            await ExecuteAsync(server.ConnectionString, $"""
                create schema {schema};
                create table {schema}.schema_migrations (
                    filename text primary key, checksum text, applied_at timestamptz not null default now());
                insert into {schema}.schema_migrations (filename, checksum) values ('{name}', '{earlier}');
                """);
            var receipt = $"select checksum from {schema}.schema_migrations where filename = '{name}'";
            var tableExists = $"select to_regclass('{schema}.widgets') is not null";

            PostgresMigrationRunner WithTarget(string file, string target) =>
                new(new PostgresMigrationRunnerOptions
                {
                    ConnectionString = server.ConnectionString,
                    Schema = schema,
                    ScriptsSubdirectory = relative,
                    DisplayName = "Upgrade fixture",
                    LockScopeName = "upgrade-fixture",
                    ConnectionStringSettingName = ConnectionVariable,
                    EarlierScriptChecksums = new Dictionary<string, IReadOnlySet<string>>
                    {
                        [name] = new HashSet<string>(StringComparer.Ordinal) { earlier }
                    },
                    UpgradeTargetChecksums = new Dictionary<string, IReadOnlySet<string>>
                    {
                        [file] = new HashSet<string>(StringComparer.Ordinal) { target }
                    }
                });

            foreach (var refused in new[] { WithTarget(name, Sha256Digest.ComputeUtf8("select 2;")), WithTarget("002_other.sql", current) })
            {
                var inspection = await refused.InspectAsync();
                inspection.ChangedScripts.Should().Equal(name);
                inspection.ChangedScriptsBlockStartup.Should().BeTrue();
                var run = () => refused.EnsureMigratedAsync();
                await run.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{name}*has changed*");
                (await ScalarAsync(server.ConnectionString, receipt)).Should().Be(earlier);
                (await ScalarAsync(server.ConnectionString, tableExists)).Should().Be(false);
            }

            var approved = WithTarget(name, current);
            (await approved.InspectAsync()).ChangedScriptsBlockStartup.Should().BeFalse();
            await approved.EnsureMigratedAsync();
            (await ScalarAsync(server.ConnectionString, receipt)).Should().Be(current);
            (await ScalarAsync(server.ConnectionString, tableExists)).Should().Be(true);
            await approved.EnsureMigratedAsync();
            (await approved.InspectAsync()).IsCurrent.Should().BeTrue();

            // A database predating checksums already has the table. Reapplying the SQL would fail.
            await ExecuteAsync(server.ConnectionString, $"update {schema}.schema_migrations set checksum = null where filename = '{name}'");
            await approved.EnsureMigratedAsync();
            (await ScalarAsync(server.ConnectionString, receipt)).Should().Be(current);
            (await ScalarAsync(server.ConnectionString, tableExists)).Should().Be(true);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [LedgerDatabaseFact]
    public async Task Inspect_UnreachableServer_Throws_SoCallersReportUnverified()
    {
        var runner = Runner("Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=2", "meridian_inspect", "DoesNotExist");

        var act = () => runner.InspectAsync();

        await act.Should().ThrowAsync<Exception>();
    }

    [LedgerDatabaseFact]
    public async Task Inspect_DistinguishesExactEquivalentMissingAndChanged_WithoutAdoptingOrWriting()
    {
        await using var server = await PostgresTestServer.CreateAsync(ConnectionVariable);
        var schema = server.CreateSchemaName("inspect");
        var scripts = Directory.CreateTempSubdirectory();
        try
        {
            var runner = Runner(server.ConnectionString, schema, scripts.FullName);
            var names = new[] { "001_exact.sql", "002_equivalent.sql", "003_missing.sql", "004_changed.sql" };
            const string insert = "insert into __SCHEMA__.widgets values (1);\n";
            await File.WriteAllTextAsync(Path.Combine(scripts.FullName, names[0]), "create table __SCHEMA__.widgets(id int);\n");
            foreach (var name in names.Skip(1))
                await File.WriteAllTextAsync(Path.Combine(scripts.FullName, name), insert);
            await runner.EnsureMigratedAsync();
            await File.WriteAllTextAsync(Path.Combine(scripts.FullName, names[1]), insert.Replace("\n", "\r\n", StringComparison.Ordinal));
            await ExecuteAsync(server.ConnectionString, $"""
                update {schema}.schema_migrations set checksum = null where filename = '003_missing.sql';
                update {schema}.schema_migrations set checksum = repeat('0',64) where filename = '004_changed.sql';
                """);
            Task<object?> Snapshot() => ScalarAsync(server.ConnectionString, $"""
                select jsonb_build_array(
                    (select jsonb_agg(to_jsonb(m) order by filename) from {schema}.schema_migrations m),
                    (select jsonb_agg(id order by id) from {schema}.widgets))::text
                """);
            var before = await Snapshot();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var inspection = await runner.InspectAsync();
                inspection.IsCurrent.Should().BeFalse();
                inspection.EquivalentLineEndings.Should().Equal(names[1]);
                inspection.MissingChecksums.Should().Equal(names[2]);
                inspection.ChangedScripts.Should().Equal(names[3]);
                inspection.ChangedScriptsBlockStartup.Should().BeTrue();
                (await Snapshot()).Should().Be(before);
            }

            await using var blocker = new NpgsqlConnection(server.ConnectionString);
            await blocker.OpenAsync();
            await using var transaction = await blocker.BeginTransactionAsync();
            await using var command = new NpgsqlCommand($"lock table {schema}.schema_migrations in access exclusive mode", blocker, transaction);
            await command.ExecuteNonQueryAsync();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            var inspect = () => runner.InspectAsync(cancellation.Token);
            await inspect.Should().ThrowAsync<OperationCanceledException>();
            await transaction.RollbackAsync();
            (await Snapshot()).Should().Be(before);
        }
        finally
        {
            scripts.Delete(recursive: true);
        }
    }

    private static PostgresMigrationRunner Runner(string connectionString, string schema, string relative) =>
        new(new PostgresMigrationRunnerOptions
        {
            ConnectionString = connectionString,
            Schema = schema,
            ScriptsSubdirectory = relative,
            DisplayName = "Inspection fixture",
            LockScopeName = "inspection-fixture",
            ConnectionStringSettingName = ConnectionVariable,
            ThrowWhenScriptsDirectoryMissing = false
        });

    private static async Task<object?> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
