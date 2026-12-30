using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Ledger;
using Meridian.Storage.Migrations;
using Npgsql;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// The ledger set refuses an edited applied script, because running an old script again can restore
/// a posting guard that a later migration replaced. Databases that recorded a version shipped before
/// this rule, or the same script with other line endings, must still start.
/// </summary>
public sealed class LedgerMigrationDriftTests
{
    private const string Receipts = "ledger_journal_schema_migrations";
    private const string Guard = "V_ledger_030__journal_immutability.sql";
    private const string RevisedAfterShipping = "V_ledger_020__fund_scope_tenant_columns.sql";

    private static string ScriptPath(string fileName)
        => Path.Combine(AppContext.BaseDirectory, "Ledger", "Migrations", fileName);

    [Fact]
    public void EarlierVersions_NameBundledScriptsAndNeverTheirCurrentContent()
    {
        LedgerEarlierMigrationVersions.Checksums.Should().NotBeEmpty();
        LedgerEarlierMigrationVersions.Targets.Keys.Should().BeEquivalentTo(LedgerEarlierMigrationVersions.Checksums.Keys);
        foreach (var (fileName, checksums) in LedgerEarlierMigrationVersions.Checksums)
        {
            File.Exists(ScriptPath(fileName)).Should().BeTrue(fileName);
            checksums.Should().OnlyContain(checksum => checksum.Length == 64);
            var sql = File.ReadAllText(ScriptPath(fileName));
            var targets = LedgerEarlierMigrationVersions.Targets[fileName];
            targets.Should().BeEquivalentTo(new[]
            {
                Sha256Digest.ComputeUtf8(sql.ReplaceLineEndings("\n")),
                Sha256Digest.ComputeUtf8(sql.ReplaceLineEndings("\r\n"))
            }, fileName);
            checksums.Should().NotIntersectWith(targets, fileName);
        }
    }

    [Theory]
    [InlineData("select 1;\nselect 2;\n", "select 1;\r\nselect 2;\r\n")]
    [InlineData("select 1;\r\nselect 2;\r\n", "select 1;\nselect 2;\n")]
    public void MatchLineEndings_TreatsTheSameScriptAsUnchanged(string applied, string bundled)
    {
        var current = Sha256Digest.ComputeUtf8(bundled);

        PostgresMigrationRunner.MatchLineEndings(Sha256Digest.ComputeUtf8(applied), current, bundled).Should().Be(current);
    }

    [Fact]
    public void MatchLineEndings_KeepsARealDifference()
    {
        var applied = Sha256Digest.ComputeUtf8("select 1;\n");

        PostgresMigrationRunner.MatchLineEndings(applied, Sha256Digest.ComputeUtf8("select 2;\r\n"), "select 2;\r\n").Should().Be(applied);
        PostgresMigrationRunner.MatchLineEndings(null, "current", "select 2;").Should().BeNull();
    }

    [Trait("Category", "Integration")]
    [LedgerDatabaseFact]
    public async Task EditedScript_IsRefused_AndNothingChanges()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var unknown = new string('0', 64);
        await SetChecksumAsync(database, Guard, unknown);
        var before = await GuardsAsync(database);
        var runner = new LedgerMigrationRunner(database.Options);

        var inspection = await runner.InspectAsync();
        inspection.ChangedScripts.Should().Equal(Guard);
        inspection.ChangedScriptsBlockStartup.Should().BeTrue();

        var start = () => runner.EnsureMigratedAsync();
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{Guard}*has changed*new migration*");

        (await GuardsAsync(database)).Should().Be(before);
        (await ChecksumAsync(database, Guard)).Should().Be(unknown);
    }

    [Trait("Category", "Integration")]
    [LedgerDatabaseFact]
    public async Task VersionShippedBeforeTheRule_StillUpgrades()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var current = await ChecksumAsync(database, RevisedAfterShipping);
        var runner = new LedgerMigrationRunner(database.Options);
        foreach (var earlier in LedgerEarlierMigrationVersions.Checksums[RevisedAfterShipping])
        {
            await SetChecksumAsync(database, RevisedAfterShipping, earlier);
            var inspection = await runner.InspectAsync();
            inspection.ChangedScripts.Should().Equal(RevisedAfterShipping);
            inspection.ChangedScriptsBlockStartup.Should().BeFalse();

            await runner.EnsureMigratedAsync();

            (await ChecksumAsync(database, RevisedAfterShipping)).Should().Be(current);
        }
    }

    [Trait("Category", "Integration")]
    [LedgerDatabaseFact]
    public async Task ReceiptsFromABuildWithOtherLineEndings_AreCurrent()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var sql = (await File.ReadAllTextAsync(ScriptPath(Guard))).ReplaceLineEndings("\n");
        var otherEndings = Sha256Digest.ComputeUtf8(sql.ReplaceLineEndings("\r\n"));
        await SetChecksumAsync(database, Guard, otherEndings);
        var before = await GuardsAsync(database);
        var runner = new LedgerMigrationRunner(database.Options);

        (await runner.InspectAsync()).IsCurrent.Should().BeTrue();
        await runner.EnsureMigratedAsync();

        (await ChecksumAsync(database, Guard)).Should().Be(otherEndings, "an unchanged script is skipped, not recorded again");
        (await GuardsAsync(database)).Should().Be(before);
    }

    [Trait("Category", "Integration")]
    [LedgerDatabaseFact]
    public async Task TenantAttribution_StillRunsAtEveryStart()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        const string attribution = "V_ledger_038__audit_safe_tenant_attribution.sql";
        var current = await ChecksumAsync(database, attribution);
        await SetChecksumAsync(database, attribution, "superseded");

        await new LedgerMigrationRunner(database.Options).EnsureMigratedAsync();

        (await ChecksumAsync(database, attribution)).Should().Be(current, "running the script records its checksum again");
    }

    private static Task SetChecksumAsync(LedgerPostgresTestDatabase database, string fileName, string checksum)
        => ScalarAsync(database, $"update {database.Options.SchemaName}.{Receipts} set checksum = '{checksum}' where filename = '{fileName}' returning filename");

    private static Task<string> ChecksumAsync(LedgerPostgresTestDatabase database, string fileName)
        => ScalarAsync(database, $"select checksum from {database.Options.SchemaName}.{Receipts} where filename = '{fileName}'");

    /// <summary>Every trigger, function and check constraint in the ledger schema.</summary>
    private static Task<string> GuardsAsync(LedgerPostgresTestDatabase database)
        => ScalarAsync(database, $"""
            select string_agg(definition, E'\n' order by definition) from (
                select pg_get_triggerdef(t.oid) as definition from pg_trigger t join pg_class c on c.oid = t.tgrelid
                 where c.relnamespace = '{database.Options.SchemaName}'::regnamespace and not t.tgisinternal
                union all select pg_get_functiondef(p.oid) from pg_proc p where p.pronamespace = '{database.Options.SchemaName}'::regnamespace
                union all select conname || pg_get_constraintdef(oid) from pg_constraint
                 where connamespace = '{database.Options.SchemaName}'::regnamespace and contype = 'c') guards
            """);

    private static async Task<string> ScalarAsync(LedgerPostgresTestDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }
}
