using FluentAssertions;
using Meridian.Contracts.EntityMaster;
using Meridian.Storage.EntityMaster;
using Meridian.TestSupport;
using Npgsql;

namespace Meridian.Tests.SecurityMaster;

/// <summary>ADR-033 entity master: LEI/CIK identity, valid-dated hierarchy and issuer links.</summary>
[Trait("Category", "Integration")]
public sealed class EntityMasterPostgresTests
{
    [SecurityMasterDatabaseFact]
    public async Task ChangedScript_StopsStartupAndPreservesTheEntityAndReceipt()
    {
        await using var server = await PostgresTestServer.CreateAsync("MERIDIAN_SECURITY_MASTER_CONNECTION_STRING");
        var schema = server.CreateSchemaName("drift");
        var options = new EntityMasterOptions { ConnectionString = server.ConnectionString, Schema = schema };
        var runner = new EntityMasterMigrationRunner(options);
        await runner.EnsureMigratedAsync();
        IEntityMasterStore store = new PostgresEntityMasterStore(options);
        var entity = await store.CreateEntityAsync(new CreateLegalEntityRequest("Recorded", null, null, "US"), "ops");
        await runner.EnsureMigratedAsync();

        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync();
        await using var change = new NpgsqlCommand($"""
            update {schema}.entity_master_schema_migrations set checksum = repeat('0', 64)
            where filename = '001_entity_master.sql'
            """, connection);
        (await change.ExecuteNonQueryAsync()).Should().Be(1);
        var start = () => runner.EnsureMigratedAsync();
        await start.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*001_entity_master.sql*has changed*new migration*");

        await using var read = new NpgsqlCommand($"""
            select receipt.checksum
            from {schema}.entity_master_schema_migrations receipt
            where receipt.filename = '001_entity_master.sql'
              and exists (select from {schema}.legal_entities
                          where entity_id = @id and legal_name = 'Recorded' and recorded_by = 'ops')
            """, connection);
        read.Parameters.AddWithValue("id", entity.EntityId);
        (await read.ExecuteScalarAsync()).Should().Be(new string('0', 64));
    }

    [SecurityMasterDatabaseFact]
    public async Task Hierarchy_And_IssuerLinks_AreValidDated()
    {
        await using var server = await PostgresTestServer.CreateAsync("MERIDIAN_SECURITY_MASTER_CONNECTION_STRING");
        IEntityMasterStore store = new PostgresEntityMasterStore(new EntityMasterOptions
        {
            ConnectionString = server.ConnectionString,
            Schema = server.CreateSchemaName("em")
        });
        await AssertHierarchyAndIssuerAsync(store);
    }

    [Fact]
    public async Task InMemoryStore_HasTheSameSemantics()
        => await AssertHierarchyAndIssuerAsync(new InMemoryEntityMasterStore());

    [Fact]
    public void Rules_NormalizeAndValidateIdentifiers()
    {
        EntityMasterRules.NormalizeCik("320193").Should().Be("0000320193");
        EntityMasterRules.NormalizeLei(" hwupkr0mpou8fgxbt394 ").Should().Be("HWUPKR0MPOU8FGXBT394");
        FluentActions.Invoking(() => EntityMasterRules.NormalizeLei("short")).Should().Throw<ArgumentException>();
    }

    private static async Task AssertHierarchyAndIssuerAsync(IEntityMasterStore store)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var group = await store.CreateEntityAsync(new CreateLegalEntityRequest("Group Holdings", $"GRP{suffix}000000000", null, "US"), "ops");
        var oldParent = await store.CreateEntityAsync(new CreateLegalEntityRequest("Old Parent", null, null, "US"), "ops");
        var issuer = await store.CreateEntityAsync(new CreateLegalEntityRequest("Issuer Inc", null, $"{Random.Shared.Next(1, 999999)}", "US"), "ops");

        await store.SetParentAsync(issuer.EntityId, oldParent.EntityId, new DateOnly(2020, 1, 1), "ops");
        await store.SetParentAsync(issuer.EntityId, group.EntityId, new DateOnly(2024, 1, 1), "ops");

        (await store.GetParentAsync(issuer.EntityId, new DateOnly(2021, 6, 1)))!.ParentEntityId.Should().Be(oldParent.EntityId);
        (await store.GetUltimateParentAsync(issuer.EntityId, new DateOnly(2025, 6, 1)))!.EntityId.Should().Be(group.EntityId);
        (await store.FindByLeiAsync(group.Lei!))!.EntityId.Should().Be(group.EntityId);

        var duplicateLei = () => store.CreateEntityAsync(new CreateLegalEntityRequest("Dup", group.Lei, null, null), "ops");
        await duplicateLei.Should().ThrowAsync<InvalidOperationException>();

        var securityId = Guid.NewGuid();
        await store.LinkIssuerAsync(securityId, issuer.EntityId, new DateOnly(2022, 1, 1), "ops");
        (await store.GetIssuerAsync(securityId, new DateOnly(2023, 1, 1)))!.IssuerEntityId.Should().Be(issuer.EntityId);
        (await store.GetIssuerAsync(securityId, new DateOnly(2021, 1, 1))).Should().BeNull();
    }
}
