using FluentAssertions;
using Meridian.Storage.FundStructure;
using Meridian.TestSupport;
using Meridian.Tests.Storage.FundAccounts;
using Npgsql;
using Xunit;

namespace Meridian.Tests.Storage.FundStructure;

[Trait("Category", "Integration")]
public sealed class FundStructureMigrationDriftTests
{
    [FundAccountDatabaseFact]
    public async Task EarlierReceiptsUpgrade_UnknownDriftPreservesRowsAndReceipt()
    {
        const string script = "001_fund_structure.sql";
        await using var server = await PostgresTestServer.CreateAsync("MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING");
        var schema = server.CreateSchemaName("drift");
        var runner = new FundStructureMigrationRunner(new FundStructureStoreOptions
        {
            ConnectionString = server.ConnectionString,
            Schema = schema
        });
        await runner.EnsureMigratedAsync();
        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync();
        async Task<object?> ScalarAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            return await command.ExecuteScalarAsync();
        }

        await ScalarAsync($"""
            insert into {schema}.organization (organization_id, code, name, base_currency, effective_from)
            values ('10000000-0000-0000-0000-000000000001', 'ORG', 'Legacy', 'USD', '2020-01-01')
            """);
        var row = $"select to_jsonb(t)::text from {schema}.organization t";
        var before = await ScalarAsync(row);
        before.Should().NotBeNull();
        var receipt = $"select checksum from {schema}.fund_structure_schema_migrations where filename = '{script}'";
        var current = await ScalarAsync(receipt);
        current.Should().NotBeNull();
        var known = FundStructureEarlierMigrationVersions.Checksums[script];
        known.Should().HaveCount(2);
        foreach (var checksum in known)
        {
            await ScalarAsync($"update {schema}.fund_structure_schema_migrations set checksum = '{checksum}' where filename = '{script}'");
            var changed = await runner.InspectAsync();
            changed.ChangedScripts.Should().Equal(script);
            changed.ChangedScriptsBlockStartup.Should().BeFalse();
            await runner.EnsureMigratedAsync();
            (await ScalarAsync(receipt)).Should().Be(current);
            (await ScalarAsync(row)).Should().Be(before);
        }

        await runner.EnsureMigratedAsync();
        (await runner.InspectAsync()).IsCurrent.Should().BeTrue();
        await ScalarAsync($"update {schema}.fund_structure_schema_migrations set checksum = repeat('0', 64) where filename = '{script}'");
        (await runner.InspectAsync()).ChangedScriptsBlockStartup.Should().BeTrue();
        var start = () => runner.EnsureMigratedAsync();
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{script}*has changed*new migration*");
        (await ScalarAsync(receipt)).Should().Be(new string('0', 64));
        (await ScalarAsync(row)).Should().Be(before);
    }
}
