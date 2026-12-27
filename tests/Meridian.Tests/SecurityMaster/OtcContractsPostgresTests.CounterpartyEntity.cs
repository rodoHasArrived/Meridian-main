using FluentAssertions;
using Meridian.Application.EntityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.EntityMaster;
using Meridian.Storage.SecurityMaster;
using Npgsql;

namespace Meridian.Tests.SecurityMaster;

public sealed partial class OtcContractsPostgresTests
{
    /// <summary>
    /// ADR-033 stage 1 on PostgreSQL: migration 080 stores the counterparty entity link, an amend without an
    /// LEI clears it, the database refuses a link without an LEI, and netting sets list by master agreement.
    /// </summary>
    [SecurityMasterDatabaseFact]
    public async Task CounterpartyEntityLink_RoundTrips_AndFollowsTheLei()
    {
        var store = new PostgresOtcContractStore(_fixture.Options);
        var entityMasterSchema = _fixture.Options.Schema + "_em";
        var entityMaster = new PostgresEntityMasterStore(new EntityMasterOptions
        {
            ConnectionString = _fixture.Options.ConnectionString,
            Schema = entityMasterSchema
        });
        try
        {
            await AssertCounterpartyEntityLinkAsync(store, entityMaster);
        }
        finally
        {
            await using var cleanup = new NpgsqlConnection(_fixture.Options.ConnectionString);
            await cleanup.OpenAsync();
            await using var drop = new NpgsqlCommand($"drop schema if exists {entityMasterSchema} cascade", cleanup);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private async Task AssertCounterpartyEntityLinkAsync(PostgresOtcContractStore store, PostgresEntityMasterStore entityMaster)
    {
        var linker = new OtcCounterpartyEntityLinker(entityMaster);
        var lei = "5493" + Guid.NewGuid().ToString("N")[..16].ToUpperInvariant();
        var request = new UpsertOtcMasterAgreementRequest(
            null, "Linked Bank", lei, "Meridian Master Fund", null, OtcMasterAgreementType.Isda2002, new DateOnly(2024, 1, 15), UpdatedBy: "casey");

        var created = await store.UpsertMasterAgreementAsync(await linker.LinkAsync(request, "casey"));
        created.CounterpartyEntityId.Should().NotBeNull();
        (await entityMaster.FindByLeiAsync(lei))!.EntityId.Should().Be(created.CounterpartyEntityId!.Value);
        (await store.GetMasterAgreementAsync(created.AgreementId))!.CounterpartyEntityId.Should().Be(created.CounterpartyEntityId);

        // An amend that drops the LEI drops the link: identity follows the LEI only.
        var amended = await store.UpsertMasterAgreementAsync(await linker.LinkAsync(
            request with { AgreementId = created.AgreementId, CounterpartyLei = null }, "casey"));
        amended.Version.Should().Be(2);
        (await store.GetMasterAgreementAsync(created.AgreementId))!.CounterpartyEntityId.Should().BeNull();

        await using (var connection = new NpgsqlConnection(_fixture.Options.ConnectionString))
        {
            await connection.OpenAsync();
            await using var bypass = new NpgsqlCommand(
                $"update {_fixture.Options.Schema}.otc_master_agreements set counterparty_entity_id = @id where agreement_id = @agreement", connection);
            bypass.Parameters.AddWithValue("id", Guid.NewGuid());
            bypass.Parameters.AddWithValue("agreement", created.AgreementId);
            await FluentActions.Awaiting(() => bypass.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        }

        var first = await store.UpsertNettingSetAsync(new UpsertOtcNettingSetRequest(null, created.AgreementId, null, "Set A", null, "casey"));
        var second = await store.UpsertNettingSetAsync(new UpsertOtcNettingSetRequest(null, created.AgreementId, null, "Set B", null, "casey"));
        (await store.ListNettingSetIdsAsync(created.AgreementId)).Should().Equal(new[] { first.NettingSetId, second.NettingSetId }.Order());
        (await store.ListNettingSetIdsAsync(Guid.NewGuid())).Should().BeEmpty();
    }
}
