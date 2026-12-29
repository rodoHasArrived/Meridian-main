using FluentAssertions;
using Meridian.Reporting;
using Meridian.Storage.Reporting;
using Npgsql;

namespace Meridian.Tests.Storage.Reporting;

[Trait("Category", "Integration")]
public sealed class FinancialDependencyIndexTests(ReportingArtifactDatabaseFixture database)
    : IClassFixture<ReportingArtifactDatabaseFixture>
{
    [ReportingDatabaseFact]
    public async Task FinancialDependencyIndex_IsVersionedScopedAndRecoverableAcrossRestartAndCorruption()
    {
        var options = database.Options;
        var index = new PostgresFinancialDependencyIndex(options);
        var key = new FinancialDependencyKey("tenant", "org", "company", "fund", "book", "run",
            new string('a', 64), new string('b', 64), FinancialDependencyMembership.Version);
        var entry = new FinancialDependencyMembership(key, [new(new("Journal", "posting"), new("Report", "run"), "Input")], []);
        await Task.WhenAll(index.StoreAsync(entry).AsTask(), index.StoreAsync(entry).AsTask());
        var reader = new PostgresFinancialDependencyIndex(options);
        var after = key with { PopulationHash = new string('f', 64) };
        await index.StoreAsync(entry with { Key = after });
        var retained = await reader.ReadAsync([key, after, key with { IndexVersion = "legacy" }]);
        retained.Should().HaveCount(2);
        retained[key].Should().BeEquivalentTo(entry);
        (await reader.ReadAsync([key with { TenantId = "another" }])).Should().BeEmpty();
        (await reader.ReadAsync([key with { CompanyId = "another" }])).Should().BeEmpty();
        (await reader.ReadAsync([key with { BookId = "another" }])).Should().BeEmpty();
        await AssertDatabaseScopeAsync(options, key.TenantId, key.CompanyId, null);

        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync();
        await CorruptAsync($"update \"{options.Schema}\".reporting_financial_dependencies set link_count = 0");
        (await reader.ReadAsync([key])).Should().BeEmpty();
        await index.StoreAsync(entry);
        (await reader.ReadAsync([key])).Should().ContainKey(key);
        await CorruptAsync($"update \"{options.Schema}\".reporting_financial_dependencies set membership_payload = decode('ff','hex')");
        (await reader.ReadAsync([key])).Should().BeEmpty();
        await index.StoreAsync(entry);
        (await reader.ReadAsync([key]))[key].Should().BeEquivalentTo(entry);

        async Task CorruptAsync(string sql)
        {
            await using var transaction = await connection.BeginTransactionAsync();
            await ReportingFinancialScope.BindAsync(connection, transaction, options.Schema, key.TenantId, key.CompanyId, null, default);
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            (await command.ExecuteNonQueryAsync()).Should().BePositive();
            await transaction.CommitAsync();
        }
    }

    internal static async Task AssertDatabaseScopeAsync(ReportingArtifactStoreOptions options, string tenant,
        string? company, string? series)
    {
        var table = company is null ? "reporting_financial_impact_revisions" : "reporting_financial_dependencies";
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync();
        await using var check = new NpgsqlCommand("""
            select c.relrowsecurity and c.relforcerowsecurity and exists
                (select 1 from pg_policy p where p.polrelid = c.oid and p.polname = @policy)
            from pg_class c join pg_namespace n on n.oid = c.relnamespace
            where n.nspname = @schema and c.relname = @table
            """, connection);
        check.Parameters.AddWithValue("schema", options.Schema);
        check.Parameters.AddWithValue("table", table);
        check.Parameters.AddWithValue("policy", table + "_scope");
        (await check.ExecuteScalarAsync()).Should().Be(true);

        // Disposable integration clusters can run as superuser. Use a built-in read-only
        // role that is still subject to RLS, without creating roles or changing privileges.
        await using var role = new NpgsqlCommand("show is_superuser", connection);
        var superuser = (string?)await role.ExecuteScalarAsync() == "on";
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await RestrictAsync(tx);
            (await HasRowsAsync(tx)).Should().BeFalse();
            await ReportingFinancialScope.BindAsync(connection, tx, options.Schema, tenant, company, series, default);
            (await HasRowsAsync(tx)).Should().BeTrue();
            await ReportingFinancialScope.BindAsync(connection, tx, options.Schema, "another-tenant", company, series, default);
            (await HasRowsAsync(tx)).Should().BeFalse();
            await ReportingFinancialScope.BindAsync(connection, tx, options.Schema, tenant, company is null ? null : "wrong-company",
                series is null ? null : "wrong-series", default);
            (await HasRowsAsync(tx)).Should().BeFalse();
            await ReportingFinancialScope.BindAsync(connection, tx, options.Schema, tenant, company, series, default);
            await tx.CommitAsync();
        }

        await using var next = await connection.BeginTransactionAsync();
        await RestrictAsync(next);
        (await HasRowsAsync(next)).Should().BeFalse("a committed scope cannot authorize the next transaction");
        await next.RollbackAsync();

        async Task RestrictAsync(NpgsqlTransaction tx)
        {
            if (!superuser)
                return;
            await using var command = new NpgsqlCommand("set local role pg_read_all_data", connection, tx);
            await command.ExecuteNonQueryAsync();
        }

        async Task<bool> HasRowsAsync(NpgsqlTransaction tx)
        {
            await using var command = new NpgsqlCommand(
                $"select exists (select 1 from \"{options.Schema}\".{table})", connection, tx);
            return (bool)(await command.ExecuteScalarAsync())!;
        }
    }
}
