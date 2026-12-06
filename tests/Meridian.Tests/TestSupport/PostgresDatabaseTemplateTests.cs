using FluentAssertions;
using Meridian.Tests.Storage;
using Meridian.TestSupport;
using Npgsql;

namespace Meridian.Tests.TestSupport;

public sealed class PostgresDatabaseTemplateTests
{
    private const string LedgerConnectionVariable = "MERIDIAN_LEDGER_CONNECTION_STRING";

    [Fact]
    public void BuildDatabaseName_UsesPrefixAndFirstTwelveHashCharacters()
    {
        PostgresDatabaseTemplate.BuildDatabaseName("ledger_full", "ABCDEF0123456789")
            .Should().Be("meridian_tpl_ledger_full_abcdef012345");
    }

    [Theory]
    [InlineData("Ledger", "abcdef0123456789")]
    [InlineData("ledger;drop", "abcdef0123456789")]
    [InlineData("ledger", "short")]
    public void BuildDatabaseName_RejectsUnsafeOrShortInputs(string prefix, string hash)
    {
        var act = () => PostgresDatabaseTemplate.BuildDatabaseName(prefix, hash);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ComputeContentHash_ChangesWhenMigrationNameBytesOrExtraInputsChange()
    {
        var root = Directory.CreateTempSubdirectory("meridian-template-hash-");
        try
        {
            var migrations = Directory.CreateDirectory(Path.Combine(root.FullName, "Migrations")).FullName;
            var script = Path.Combine(migrations, "V_001__first.sql");
            File.WriteAllText(script, "create table __SCHEMA__.a (id int);");

            var original = PostgresDatabaseTemplate.ComputeContentHash([migrations], "v1");
            PostgresDatabaseTemplate.ComputeContentHash([migrations], "v1").Should().Be(original);
            PostgresDatabaseTemplate.ComputeContentHash([migrations], "v2").Should().NotBe(original);

            File.WriteAllText(script, "create table __SCHEMA__.a (id bigint);");
            var edited = PostgresDatabaseTemplate.ComputeContentHash([migrations], "v1");
            edited.Should().NotBe(original);

            File.Move(script, Path.Combine(migrations, "V_002__first.sql"));
            PostgresDatabaseTemplate.ComputeContentHash([migrations], "v1").Should().NotBe(edited);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("true", false)]
    [InlineData("false", true)]
    [InlineData(" FALSE ", true)]
    [InlineData("0", true)]
    public void IsDisabledByEnvironment_OnlyFalseOrZeroTurnsTemplatesOff(string? value, bool disabled)
    {
        PostgresDatabaseTemplate.IsDisabledByEnvironment(
                name => name == PostgresDatabaseTemplate.EnabledEnvironmentVariable ? value : null)
            .Should().Be(disabled);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task LedgerDatabases_AreIsolatedClonesThatAreDroppedOnDispose()
    {
        if (!TemplatesApply())
            return;

        var first = await LedgerPostgresTestDatabase.CreateAsync();
        string firstDatabase;
        await using (var second = await LedgerPostgresTestDatabase.CreateAsync())
        {
            first.ClonedFromTemplate.Should().BeTrue();
            second.ClonedFromTemplate.Should().BeTrue();
            first.Options.SchemaName.Should().Be(LedgerTestTemplate.LedgerSchema);
            firstDatabase = DatabaseOf(first.Options.ConnectionString);
            firstDatabase.Should().StartWith(PostgresDatabaseTemplate.CloneDatabasePrefix)
                .And.NotBe(DatabaseOf(second.Options.ConnectionString));

            var periodId = Guid.NewGuid();
            await first.SavePeriodAsync(periodId, "Open");
            (await first.JournalStore.GetPeriodAsync(periodId)).Should().NotBeNull();
            (await second.JournalStore.GetPeriodAsync(periodId)).Should().BeNull();
        }

        await first.DisposeAsync();
        (await DatabaseExistsAsync(firstDatabase)).Should().BeFalse();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task ConcurrentBuildsOfOneTemplate_SettleOnASingleTemplateDatabase()
    {
        if (!TemplatesApply())
            return;

        const int Builders = 2;
        var source = Source();

        // Every builder finishes migrating before any of them renames, so the renames onto the
        // template name collide instead of depending on how the two builds happen to interleave.
        var migrated = 0;
        var allMigrated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var template = new PostgresDatabaseTemplate("race", Guid.NewGuid().ToString("N"), async (connectionString, ct) =>
        {
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = "create schema race; create table race.marker (id int);";
                await command.ExecuteNonQueryAsync(ct);
            }

            if (Interlocked.Increment(ref migrated) == Builders)
                allMigrated.TrySetResult();
            await allMigrated.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        });

        // A different application name gives each caller its own in-process build, standing in for
        // CI's two concurrent test processes racing to publish the same template.
        var variables = Enumerable.Range(0, Builders)
            .Select(index => $"MERIDIAN_TEST_TEMPLATE_RACE_{index}_{Guid.NewGuid():N}").ToArray();
        for (var i = 0; i < variables.Length; i++)
            Environment.SetEnvironmentVariable(variables[i],
                new NpgsqlConnectionStringBuilder(source) { ApplicationName = $"template-race-{i}" }.ConnectionString);

        PostgresTestServer[] servers = [];
        try
        {
            servers = await Task.WhenAll(variables.Select(variable =>
                PostgresTestServer.CreateFromTemplateAsync(variable, template)));

            servers.Should().OnlyContain(server => server.ClonedFromTemplate);
            foreach (var server in servers)
            {
                await using var connection = new NpgsqlConnection(server.ConnectionString);
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "select count(*) from race.marker";
                (await command.ExecuteScalarAsync()).Should().Be(0L);
            }

            (await DatabaseNamesLikeAsync(template.DatabaseName + "%"))
                .Should().Equal(template.DatabaseName);
        }
        finally
        {
            foreach (var server in servers)
                await server.DisposeAsync();
            foreach (var variable in variables)
                Environment.SetEnvironmentVariable(variable, null);
            await ExecuteAsync(source, $"ALTER DATABASE \"{template.DatabaseName}\" IS_TEMPLATE false", ignoreErrors: true);
            await ExecuteAsync(source, $"DROP DATABASE IF EXISTS \"{template.DatabaseName}\" WITH (FORCE)", ignoreErrors: false);
        }
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task RoleWithoutCreateDb_FallsBackToTheSchemaPath()
    {
        if (!TemplatesApply())
            return;

        var source = Source();
        var role = $"meridian_nocreatedb_{Guid.NewGuid():N}"[..40];
        const string password = "template-fallback";
        var variable = $"MERIDIAN_TEST_TEMPLATE_FALLBACK_{Guid.NewGuid():N}";
        await ExecuteAsync(source, $"CREATE ROLE \"{role}\" LOGIN NOCREATEDB PASSWORD '{password}'", ignoreErrors: false);
        try
        {
            Environment.SetEnvironmentVariable(variable,
                new NpgsqlConnectionStringBuilder(source) { Username = role, Password = password, Pooling = false }.ConnectionString);
            var template = new PostgresDatabaseTemplate("fallback", Guid.NewGuid().ToString("N"),
                (_, _) => throw new InvalidOperationException("A role without CREATEDB must never migrate a template."));

            await using var server = await PostgresTestServer.CreateFromTemplateAsync(variable, template);

            server.ClonedFromTemplate.Should().BeFalse();
            server.ConnectionString.Should().Be(Environment.GetEnvironmentVariable(variable));
            (await DatabaseNamesLikeAsync(template.DatabaseName + "%")).Should().BeEmpty();
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            await ExecuteAsync(source, $"DROP ROLE IF EXISTS \"{role}\"", ignoreErrors: false);
        }
    }

    // Container-backed runs and an explicit opt-out keep the per-schema path by design.
    private static bool TemplatesApply()
        => PostgresTestServer.ResolveExternalConnectionString(LedgerConnectionVariable) is not null
           && !PostgresDatabaseTemplate.IsDisabledByEnvironment();

    private static string Source() => PostgresTestServer.ResolveExternalConnectionString(LedgerConnectionVariable)!;

    private static string DatabaseOf(string connectionString)
        => new NpgsqlConnectionStringBuilder(connectionString).Database!;

    private static async Task<bool> DatabaseExistsAsync(string name)
        => (await DatabaseNamesLikeAsync(name)).Count == 1;

    private static async Task<IReadOnlyList<string>> DatabaseNamesLikeAsync(string pattern)
    {
        await using var connection = new NpgsqlConnection(Source());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "select datname from pg_database where datname like @pattern order by datname";
        command.Parameters.AddWithValue("pattern", pattern);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            names.Add(reader.GetString(0));
        return names;
    }

    private static async Task ExecuteAsync(string connectionString, string sql, bool ignoreErrors)
    {
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
        catch (PostgresException) when (ignoreErrors)
        {
        }
    }
}
