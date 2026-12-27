using System.Diagnostics;
using FluentAssertions;
using Meridian.Storage.Migrations;
using Meridian.TestSupport;
using Npgsql;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// DL-27: scripts ran under the query timeout, so a slow backfill failed at every start, and a script
/// could wait for a table lock without a limit of its own.
/// </summary>
public sealed class PostgresMigrationRunnerTimeoutTests
{
    private const string ConnectionVariable = "MERIDIAN_LEDGER_CONNECTION_STRING";

    [Theory]
    [InlineData("Host=h", 3600)]
    [InlineData("Host=h;Command Timeout=5", 3600)]
    [InlineData("Host=h;Command Timeout=7200", 7200)]
    [InlineData("Host=h;Command Timeout=0", 0)]
    public void ScriptTimeout_NeverShortensWhatTheOperatorConfigured(string configured, int expected)
        => new NpgsqlConnectionStringBuilder(PostgresMigrationRunner.ScriptConnectionString(configured, TimeSpan.FromHours(1)))
            .CommandTimeout.Should().Be(expected);

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task SlowScript_OutlastsTheQueryTimeout_AndStopsAtItsOwn()
    {
        await using var server = await PostgresTestServer.CreateAsync(ConnectionVariable);
        using var scripts = new Scripts("select pg_sleep(2); create table __SCHEMA__.moved (id integer);");
        var schema = server.CreateSchemaName("slow_script");
        var impatient = new NpgsqlConnectionStringBuilder(server.ConnectionString) { CommandTimeout = 1 }.ConnectionString;

        var tooShort = () => Runner(impatient, schema, scripts, script: TimeSpan.FromSeconds(1)).EnsureMigratedAsync();
        await tooShort.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*'001_step.sql' did not finish within 1 seconds*Command Timeout*");
        (await ExistsAsync(server, $"{schema}.moved")).Should().BeFalse();

        await Runner(impatient, schema, scripts).EnsureMigratedAsync();
        (await ExistsAsync(server, $"{schema}.moved")).Should().BeTrue();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task ScriptBehindAnOpenReader_IsRefusedQuickly_ThenAppliesOnceTheReaderIsGone()
    {
        await using var server = await PostgresTestServer.CreateAsync(ConnectionVariable);
        var schema = server.CreateSchemaName("locked_script");
        using var scripts = new Scripts("alter table __SCHEMA__.busy add column added integer;");
        await ExecuteAsync(server, $"create schema if not exists {schema}; create table {schema}.busy (id integer);");
        var runner = Runner(server.ConnectionString, schema, scripts, locks: TimeSpan.FromMilliseconds(200));

        await using (var reader = new NpgsqlConnection(server.ConnectionString))
        {
            await reader.OpenAsync();
            await using var open = await reader.BeginTransactionAsync();
            await using (var read = new NpgsqlCommand($"select count(*) from {schema}.busy", reader, open))
                await read.ExecuteScalarAsync();

            var watch = Stopwatch.StartNew();
            var act = () => runner.EnsureMigratedAsync();
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'001_step.sql' could not lock a table*");
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20));
        }

        await runner.EnsureMigratedAsync();
        (await runner.InspectAsync()).IsCurrent.Should().BeTrue();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task SecondStarter_WaitsForTheFirstLongerThanTheTableLockLimit()
    {
        await using var server = await PostgresTestServer.CreateAsync(ConnectionVariable);
        var schema = server.CreateSchemaName("two_starters");
        using var scripts = new Scripts("select pg_sleep(2); create table __SCHEMA__.moved (id integer);");

        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Runner(server.ConnectionString, schema, scripts, locks: TimeSpan.FromMilliseconds(200)).EnsureMigratedAsync()));

        (await ExistsAsync(server, $"{schema}.moved")).Should().BeTrue();
    }

    private static PostgresMigrationRunner Runner(
        string connectionString, string schema, Scripts scripts, TimeSpan? script = null, TimeSpan? locks = null) =>
        new(new PostgresMigrationRunnerOptions
        {
            ConnectionString = connectionString,
            Schema = schema,
            ScriptsSubdirectory = scripts.RelativePath,
            DisplayName = "Timeout fixture",
            LockScopeName = "timeout-fixture",
            ConnectionStringSettingName = ConnectionVariable,
            ScriptTimeout = script ?? TimeSpan.FromHours(1),
            LockTimeout = locks ?? TimeSpan.FromSeconds(30),
        });

    private static async Task<bool> ExistsAsync(PostgresTestServer server, string table)
    {
        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"select to_regclass('{table}') is not null", connection);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(PostgresTestServer server, string sql)
    {
        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class Scripts : IDisposable
    {
        private readonly string _path;

        public Scripts(string sql)
        {
            _path = Path.Combine(AppContext.BaseDirectory, RelativePath);
            Directory.CreateDirectory(_path);
            File.WriteAllText(Path.Combine(_path, "001_step.sql"), sql);
        }

        public string RelativePath { get; } = $"timeout-fixture-{Guid.NewGuid():N}";

        public void Dispose() => Directory.Delete(_path, recursive: true);
    }
}
