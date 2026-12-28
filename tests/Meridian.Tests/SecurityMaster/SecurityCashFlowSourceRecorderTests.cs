using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Application.SecurityMaster.Rebuild;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// A cash-flow source keeps the confirmer a request names beside the signed-in person who stored it, and
/// every accepted assignment stays in an append-only history.
/// </summary>
public sealed class SecurityCashFlowSourceRecorderTests(SecurityMasterDatabaseFixture fixture) : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task PostgresStore_KeepsEveryAssignment_AndRefusesToRewriteHistory()
    {
        var options = fixture.Options;
        var securityId = await CreateSecurityAsync(options);
        var store = new PostgresSecurityMasterCashFlowStore(options);
        var service = Service(store);

        await service.UpsertCashFlowSourceAsync(Client(securityId, "Pat at Client Co", "ops.jordan"));
        await service.UpsertCashFlowSourceAsync(
            new(securityId, StructuredCashFlowSourceKind.CalculatedBullet, false, null, "ops.riley", Force: true));

        (await store.GetSourceAsync(securityId))!.RecordedBy.Should().Be("ops.riley");
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync();
        await using var read = new NpgsqlCommand(
            $"select source_kind || '/' || coalesce(client_confirmed_by, '-') || '/' || recorded_by from {options.Schema}.security_cashflow_source_history where security_id = $1 order by history_id", connection)
        { Parameters = { new() { Value = securityId } } };
        var history = new List<string>();
        await using (var reader = await read.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                history.Add(reader.GetString(0));
        }

        history.Should().Equal("ClientProvided/Pat at Client Co/ops.jordan", "CalculatedBullet/-/ops.riley");
        foreach (var sql in new[] { "update {0} set recorded_by = 'someone.else'", "delete from {0}", "truncate {0}" })
        {
            await using var rewrite = new NpgsqlCommand(string.Format(System.Globalization.CultureInfo.InvariantCulture, sql, $"{options.Schema}.security_cashflow_source_history"), connection);
            (await FluentActions.Invoking(() => rewrite.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("23514");
        }
    }

    internal static SecurityMasterCashFlowService Service(ISecurityMasterCashFlowStore store)
        => new(store, Array.Empty<IStructuredCashFlowProvider>(),
            Substitute.For<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>(), NullLogger<SecurityMasterCashFlowService>.Instance);

    internal static UpsertCashFlowSourceRequest Client(Guid securityId, string confirmedBy, string actor)
        => new(securityId, StructuredCashFlowSourceKind.ClientProvided, true, confirmedBy, actor);

    private static async Task<Guid> CreateSecurityAsync(SecurityMasterOptions options)
    {
        var events = new PostgresSecurityMasterEventStore(options);
        var snapshots = new PostgresSecurityMasterSnapshotStore(options);
        using var service = new SecurityMasterService(events, snapshots, new PostgresSecurityMasterStore(options),
            new SecurityMasterAggregateRebuilder(events, snapshots), options, NullLogger<SecurityMasterService>.Instance);
        var id = Guid.NewGuid();
        await service.CreateAsync(new CreateSecurityRequest(id, "Bond",
            JsonSerializer.SerializeToElement(new { displayName = "Synthetic 4.25% 2034", currency = "USD" }),
            JsonSerializer.SerializeToElement(new { maturity = "2034-05-15", couponType = "Fixed", couponRate = 4.25m }),
            [new SecurityIdentifierDto(SecurityIdentifierKind.InternalCode, $"CFS-{id:N}"[..16], true, DateTimeOffset.UtcNow)],
            DateTimeOffset.UtcNow, "test", "ops.jordan", null, "Cash-flow source history"));
        return id;
    }
}

/// <summary>The same rules without a database, so they run where Docker is not available.</summary>
public sealed class SecurityCashFlowSourceUpsertTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task Upsert_RecordsTheActor_AndReportsABlockedUpdate()
    {
        var securityId = Guid.NewGuid();
        var store = Substitute.For<ISecurityMasterCashFlowStore>();
        var service = SecurityCashFlowSourceRecorderTests.Service(store);

        (await service.UpsertCashFlowSourceAsync(SecurityCashFlowSourceRecorderTests.Client(securityId, "Pat at Client Co", "ops.jordan"))).Should().BeTrue();
        await store.Received(1).UpsertSourceAsync(
            Arg.Is<SecurityCashFlowSourceDto>(row => row.ClientConfirmedBy == "Pat at Client Co" && row.RecordedBy == "ops.jordan"),
            Arg.Any<CancellationToken>());

        store.GetSourceAsync(securityId, Arg.Any<CancellationToken>()).Returns(new SecurityCashFlowSourceDto(
            securityId, StructuredCashFlowSourceKind.ClientProvided, DateTimeOffset.UtcNow, true, "Pat at Client Co", DateTimeOffset.UtcNow));
        store.ClearReceivedCalls();
        var refresh = new UpsertCashFlowSourceRequest(securityId, StructuredCashFlowSourceKind.CalculatedBullet, false, null, "ops.jordan");

        (await service.UpsertCashFlowSourceAsync(refresh)).Should().BeFalse();
        await store.DidNotReceiveWithAnyArgs().UpsertSourceAsync(default!, default);
        (await service.UpsertCashFlowSourceAsync(refresh with { Force = true })).Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ASourceStoredBeforeTheRecorderExisted_SerializesWithoutTheField()
        => JsonSerializer.Serialize(new SecurityCashFlowSourceDto(Guid.Empty, StructuredCashFlowSourceKind.CalculatedBullet, null, false, null, null))
            .Should().NotContain("RecordedBy");
}
