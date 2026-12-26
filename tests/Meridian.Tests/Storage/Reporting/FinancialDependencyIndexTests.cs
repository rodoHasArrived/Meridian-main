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

        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"update \"{options.Schema}\".reporting_financial_dependencies set link_count = 0";
        await command.ExecuteNonQueryAsync();
        (await reader.ReadAsync([key])).Should().BeEmpty();
        await index.StoreAsync(entry);
        (await reader.ReadAsync([key])).Should().ContainKey(key);
        command.CommandText = $"update \"{options.Schema}\".reporting_financial_dependencies set membership_payload = decode('ff','hex')";
        await command.ExecuteNonQueryAsync();
        (await reader.ReadAsync([key])).Should().BeEmpty();
        await index.StoreAsync(entry);
        (await reader.ReadAsync([key]))[key].Should().BeEquivalentTo(entry);
    }
}
