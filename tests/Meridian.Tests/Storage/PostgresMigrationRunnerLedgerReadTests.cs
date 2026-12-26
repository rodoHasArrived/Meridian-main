using System.Collections.Concurrent;
using System.Diagnostics;
using FluentAssertions;
using Meridian.Storage.Migrations;
using Meridian.TestSupport;
using Npgsql;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// A start reads the applied migrations once, however many scripts are bundled, and still decides
/// for each script exactly as before. The host runs every migration set at every start, so a read
/// for each script added a database round trip for each one.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresMigrationRunnerLedgerReadTests
{
    private const string ConnectionVariable = "MERIDIAN_LEDGER_CONNECTION_STRING";

    [LedgerDatabaseFact]
    public async Task EnsureMigrated_WhenNothingIsPending_RunsTheSameCommandsForAnyNumberOfScripts()
    {
        await using var server = await PostgresTestServer.CreateAsync(ConnectionVariable);

        var few = await CountCommandsOfSecondStartAsync(server, scriptCount: 2);
        var many = await CountCommandsOfSecondStartAsync(server, scriptCount: 40);

        few.Should().BePositive("the listener must see the runner's commands");
        many.Should().Be(few);
    }

    [LedgerDatabaseFact]
    public async Task EnsureMigrated_DecidesEachScriptFromItsOwnRecordedRow()
    {
        await using var server = await PostgresTestServer.CreateAsync(ConnectionVariable);
        var schema = server.CreateSchemaName("ledger_read");
        using var scripts = new ScriptDirectory();
        // Every execution of a script leaves a row, so the runs of each one can be counted.
        scripts.Write("001_create.sql", "create table if not exists __SCHEMA__.runs (script text);\n");
        foreach (var name in new[] { "002_same", "003_no_checksum", "004_changed", "005_repeatable" })
            scripts.WriteRun(name);
        var runner = Runner(server, schema, scripts, MigrationDriftPolicy.Reapply, "005_repeatable.sql");
        await runner.EnsureMigratedAsync();

        await ExecuteAsync(server, $"update {schema}.schema_migrations set checksum = null where filename = '003_no_checksum.sql'");
        scripts.WriteRun("004_changed", "-- revised\n");
        scripts.WriteRun("006_new");
        await runner.EnsureMigratedAsync();

        (await RunsAsync(server, schema)).Should().BeEquivalentTo(new Dictionary<string, long>
        {
            ["002_same"] = 1,
            ["003_no_checksum"] = 1,
            ["004_changed"] = 2,
            ["005_repeatable"] = 2,
            ["006_new"] = 1,
        });
        var state = await runner.InspectAsync();
        state.IsCurrent.Should().BeTrue("missing and changed checksums are recorded again");

        // The strict policy refuses the same edit and records nothing.
        scripts.WriteRun("004_changed", "-- revised again\n");
        scripts.WriteRun("007_after_refusal");
        var strict = () => Runner(server, schema, scripts, MigrationDriftPolicy.Throw).EnsureMigratedAsync();
        await strict.Should().ThrowAsync<InvalidOperationException>().WithMessage("*004_changed.sql*has changed*");
        (await RunsAsync(server, schema)).Should().NotContainKey("007_after_refusal");
    }

    private static async Task<int> CountCommandsOfSecondStartAsync(PostgresTestServer server, int scriptCount)
    {
        var schema = server.CreateSchemaName($"ledger_read_{scriptCount}");
        using var scripts = new ScriptDirectory();
        for (var index = 1; index <= scriptCount; index++)
            scripts.Write($"{index:D3}_step.sql", $"create table __SCHEMA__.step_{index} (id integer);\n");
        var runner = Runner(server, schema, scripts, MigrationDriftPolicy.Throw);
        await runner.EnsureMigratedAsync();

        // Other tests may use Npgsql at the same time, so count only this start's own commands.
        using var parent = new Activity("second start").SetIdFormat(ActivityIdFormat.W3C).Start();
        var traceId = parent.TraceId;
        var commands = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Parent.TraceId == traceId ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            // A listener is also told about activities that only another test's listener recorded.
            ActivityStopped = activity =>
            {
                if (activity.TraceId == traceId)
                    commands.Add(activity);
            },
        };
        ActivitySource.AddActivityListener(listener);
        await runner.EnsureMigratedAsync();
        return commands.Count(static activity => activity.GetTagItem("db.query.text") is not null);
    }

    private static PostgresMigrationRunner Runner(
        PostgresTestServer server,
        string schema,
        ScriptDirectory scripts,
        MigrationDriftPolicy driftPolicy,
        params string[] repeatable) =>
        new(new PostgresMigrationRunnerOptions
        {
            ConnectionString = server.ConnectionString,
            Schema = schema,
            ScriptsSubdirectory = scripts.RelativePath,
            DisplayName = "Ledger read fixture",
            LockScopeName = "ledger-read-fixture",
            ConnectionStringSettingName = ConnectionVariable,
            DriftPolicy = driftPolicy,
            RepeatableMigrationFileNames = repeatable.ToHashSet(StringComparer.Ordinal),
        });

    private static async Task<Dictionary<string, long>> RunsAsync(PostgresTestServer server, string schema)
    {
        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"select script, count(*) from {schema}.runs group by script", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var runs = new Dictionary<string, long>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
            runs[reader.GetString(0)] = reader.GetInt64(1);
        return runs;
    }

    private static async Task ExecuteAsync(PostgresTestServer server, string sql)
    {
        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class ScriptDirectory : IDisposable
    {
        private readonly string _path;

        public ScriptDirectory()
        {
            _path = Path.Combine(AppContext.BaseDirectory, RelativePath);
            Directory.CreateDirectory(_path);
        }

        public string RelativePath { get; } = $"ledger-read-fixture-{Guid.NewGuid():N}";

        public void Write(string fileName, string sql) => File.WriteAllText(Path.Combine(_path, fileName), sql);

        public void WriteRun(string name, string prefix = "")
            => Write($"{name}.sql", $"{prefix}insert into __SCHEMA__.runs values ('{name}');\n");

        public void Dispose() => Directory.Delete(_path, recursive: true);
    }
}
