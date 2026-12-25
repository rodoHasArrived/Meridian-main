using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Storage.FundStructure;
using Meridian.Tests.Storage.FundAccounts;
using Npgsql;

namespace Meridian.Tests.Storage.FundStructure;

/// <summary>
/// ADR-033 stage 2 persistence: entity-master links and link proposals are tenant-scoped, append-only and
/// version-checked, with identical retries returning the retained version, in every store.
/// </summary>
public sealed class EntityMasterLinkStoreTests
{
    [Fact]
    public Task InMemoryStore_IsAppendOnlyAndTenantScoped() => AssertContractAsync(new InMemoryEntityMasterLinkStore(), Guid.NewGuid(), Guid.NewGuid());

    [Fact]
    public async Task FileStore_IsAppendOnlyAndTenantScoped_AndSurvivesReopen()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-entity-master-links-" + Guid.NewGuid().ToString("N"));
        try
        {
            var entity = Guid.NewGuid();
            await AssertContractAsync(new FileEntityMasterLinkStore(root), entity, Guid.NewGuid());
            (await new FileEntityMasterLinkStore(root).GetLinkHistoryAsync("tenant-a", entity)).Should().HaveCount(2);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    internal static async Task AssertContractAsync(IEntityMasterLinkStore store, Guid entity, Guid successor)
    {
        var master = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
        var first = new FundStructureEntityMasterLinkDto("tenant-a", entity, 1, master, "Registered legal entity", "retained://lei-certificate",
            "operator-a", at, Guid.NewGuid());
        (await store.AppendLinkAsync(first, 0)).Should().Be(first);
        (await store.AppendLinkAsync(first, 0)).Should().Be(first, "an identical retry returns the retained version");
        await FluentActions.Awaiting(() => store.AppendLinkAsync(first with { Version = 2, Reason = "stale" }, 0))
            .Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Awaiting(() => store.AppendLinkAsync(first with { Version = 2, Reason = " " }, 1))
            .Should().ThrowAsync<InvalidOperationException>();

        await FluentActions.Awaiting(() => store.AppendLinkAsync(first with { FundStructureEntityId = successor, LifecycleEventId = Guid.NewGuid() }, 0))
            .Should().ThrowAsync<InvalidOperationException>("one master entity is linked to one legal entity per tenant");

        var unlink = first with { Version = 2, MasterEntityId = null, Reason = "Linked in error", LifecycleEventId = Guid.NewGuid() };
        await store.AppendLinkAsync(unlink, 1);
        (await store.GetLinkHistoryAsync("tenant-a", entity)).Select(item => item.Version).Should().Equal(1, 2);
        (await store.ListCurrentLinksAsync("tenant-a")).Should().ContainSingle().Which.MasterEntityId.Should().BeNull();
        (await store.GetLinkHistoryAsync("tenant-b", entity)).Should().BeEmpty();
        await FluentActions.Awaiting(() => store.ListCurrentLinksAsync("all")).Should().ThrowAsync<UnauthorizedAccessException>();

        var proposal = new EntityMasterLinkProposalDto("tenant-a", Guid.NewGuid(), 1, EntityMasterLinkProposalKindDto.MergerSuccessorParent,
            EntityMasterLinkProposalStatusDto.Proposed, entity, successor, 2, new string('a', 64), "recorder", master, Guid.NewGuid(),
            new DateOnly(2026, 6, 1), true, "proposer", at);
        (await store.AppendProposalAsync(proposal, 0)).Should().Be(proposal);
        await FluentActions.Awaiting(() => store.AppendProposalAsync(proposal with
        {
            Version = 2,
            Status = EntityMasterLinkProposalStatusDto.Confirmed,
            ProposedParentMasterEntityId = Guid.NewGuid(),
            DecidedBy = "reviewer",
            DecidedAtUtc = at,
            DecisionReason = "ok"
        }, 1))
            .Should().ThrowAsync<InvalidOperationException>("a decision cannot change what was proposed");
        var confirmed = proposal with { Version = 2, Status = EntityMasterLinkProposalStatusDto.Confirmed, DecidedBy = "reviewer", DecidedAtUtc = at, DecisionReason = "Merger evidenced" };
        await store.AppendProposalAsync(confirmed, 1);
        await FluentActions.Awaiting(() => store.AppendProposalAsync(confirmed with { Version = 3, Status = EntityMasterLinkProposalStatusDto.Rejected }, 2))
            .Should().ThrowAsync<InvalidOperationException>("a decided proposal is final");
        (await store.GetProposalAsync("tenant-a", proposal.ProposalId))!.Status.Should().Be(EntityMasterLinkProposalStatusDto.Confirmed);
        (await store.ListProposalsAsync("tenant-a")).Should().ContainSingle().Which.Version.Should().Be(2);
        (await store.GetProposalAsync("tenant-b", proposal.ProposalId)).Should().BeNull();
    }
}

/// <summary>The same contract on PostgreSQL (fund-structure migration 010), plus the immutability triggers.</summary>
[Trait("Category", "Integration")]
public sealed class EntityMasterLinkPostgresTests(FundAccountDatabaseFixture fixture) : IClassFixture<FundAccountDatabaseFixture>
{
    [FundAccountDatabaseFact]
    public async Task PostgresStore_IsAppendOnlyTenantScopedAndImmutable()
    {
        var options = new FundStructureStoreOptions { ConnectionString = fixture.Options.ConnectionString, Schema = "fs_em_link_" + Guid.NewGuid().ToString("N") };
        try
        {
            await new FundStructureMigrationRunner(options).EnsureMigratedAsync();
            var entities = new PostgresFundStructureStore(options);
            var entity = await CreateEntityAsync(entities, "EML-A");
            var successor = await CreateEntityAsync(entities, "EML-B");
            await EntityMasterLinkStoreTests.AssertContractAsync(new PostgresEntityMasterLinkStore(options), entity, successor);

            await using var connection = new NpgsqlConnection(options.ConnectionString);
            await connection.OpenAsync();
            foreach (var sql in new[]
            {
                $"update {options.Schema}.legal_entity_master_link set master_entity_id = null",
                $"delete from {options.Schema}.entity_master_link_proposal",
                $"truncate {options.Schema}.legal_entity_master_link",
            })
            {
                await using var mutation = new NpgsqlCommand(sql, connection);
                await FluentActions.Awaiting(() => mutation.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
            }
        }
        finally { await FundAccountDatabaseFixture.DropSchemaAsync(options.ConnectionString, options.Schema); }
    }

    private static async Task<Guid> CreateEntityAsync(PostgresFundStructureStore store, string code)
    {
        var entity = new LegalEntitySummaryDto(Guid.NewGuid(), LegalEntityTypeDto.Vehicle, code, code, "US", "USD", true,
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), null);
        await store.UpsertLegalEntityAsync(entity);
        await store.StampNodeTenantAsync(entity.EntityId, "tenant-a");
        return entity.EntityId;
    }
}
