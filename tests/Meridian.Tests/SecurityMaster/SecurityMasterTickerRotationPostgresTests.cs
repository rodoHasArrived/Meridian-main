using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ContractSecurityMasterQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Primary-identifier rotation against PostgreSQL (integrity plan slice 2a; Security Master review
/// Priority 2 step 1). A ticker change ABC → XYZ on a security whose ticker is its primary identifier
/// keeps the same <c>security_id</c>, updates the normalized primary-identifier unique index
/// (migration 032) in the same write, and answers as-of identifier lookups by era.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SecurityMasterTickerRotationPostgresTests : IClassFixture<SecurityMasterDatabaseFixture>
{
    private readonly SecurityMasterDatabaseFixture _fixture;

    public SecurityMasterTickerRotationPostgresTests(SecurityMasterDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SecurityMasterDatabaseFact]
    public async Task TickerChange_OnAPrimaryTicker_KeepsTheSecurityId_AndResolvesEachTickerInItsEra()
    {
        var eventStore = new PostgresSecurityMasterEventStore(_fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshotStore = new PostgresSecurityMasterSnapshotStore(_fixture.Options);
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var service = new SecurityMasterService(
            eventStore,
            snapshotStore,
            store,
            new SecurityMasterAggregateRebuilder(eventStore, snapshotStore),
            _fixture.Options,
            NullLogger<SecurityMasterService>.Instance);

        // Unique tickers keep this test independent of other rows in the shared database.
        var suffix = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var oldTicker = $"ABC{suffix}";
        var newTicker = $"XYZ{suffix}";
        var listedAt = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-30));
        var renamedAt = listedAt.AddDays(20);
        var securityId = Guid.NewGuid();

        await service.CreateAsync(new CreateSecurityRequest(
            securityId,
            "Equity",
            JsonSerializer.SerializeToElement(new
            {
                displayName = "Rotation Common",
                currency = "USD",
                countryOfRisk = "US",
                issuerName = "Rotation Corp",
                exchange = "XNYS",
                lotSize = 1,
                tickSize = 0.01m
            }),
            JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
            [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, oldTicker, true, listedAt, null, null)],
            listedAt,
            "csv-import",
            "codex",
            null,
            "initial create"));

        var queryService = Substitute.For<ContractSecurityMasterQueryService>();
        queryService.GetByIdAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(_ => store.GetDetailAsync(securityId, CancellationToken.None));
        var tickerChanges = new SecurityMasterTickerChangeService(
            queryService, service, NullLogger<SecurityMasterTickerChangeService>.Instance);

        var renamed = await tickerChanges.RecordAsync(new RecordTickerChangeRequest(
            securityId, oldTicker, newTicker, renamedAt, "symbology-steward", $"Ticker change {oldTicker} -> {newTicker}."));

        renamed.SecurityId.Should().Be(securityId);
        renamed.Version.Should().Be(2);

        (await Resolve(store, oldTicker, renamedAt.AddDays(-1)))?.SecurityId.Should().Be(securityId,
            "before the change the old ticker still names the security");
        (await Resolve(store, newTicker, renamedAt.AddDays(1)))?.SecurityId.Should().Be(securityId,
            "after the change the new ticker names the same security");
        (await Resolve(store, newTicker, renamedAt.AddDays(-1))).Should().BeNull(
            "the new ticker did not exist before the change");
        (await Resolve(store, oldTicker, DateTimeOffset.UtcNow)).Should().BeNull(
            "the old ticker no longer names the security today");

        // A -> B -> A -> C must not extend the first A over the B interval, even in the
        // latest normalized index, which is rebuilt from the entire identifier list.
        var returnedAt = renamedAt.AddDays(3);
        var finalAt = renamedAt.AddDays(6);
        var finalTicker = $"END{suffix}";
        await tickerChanges.RecordAsync(new RecordTickerChangeRequest(
            securityId, newTicker, oldTicker, returnedAt, "symbology-steward", null));
        var current = await tickerChanges.RecordAsync(new RecordTickerChangeRequest(
            securityId, oldTicker, finalTicker, finalAt, "symbology-steward", null));

        current.Version.Should().Be(4);
        current.Identifiers.Where(i => i.Value == oldTicker).OrderBy(i => i.ValidFrom)
            .Select(i => i.ValidTo).Should().Equal(renamedAt, finalAt);
        (await Resolve(store, oldTicker, renamedAt)).Should().BeNull();
        (await Resolve(store, newTicker, renamedAt))?.SecurityId.Should().Be(securityId);
        (await Resolve(store, oldTicker, returnedAt))?.SecurityId.Should().Be(securityId);
        (await Resolve(store, newTicker, returnedAt)).Should().BeNull();
        (await Resolve(store, oldTicker, finalAt)).Should().BeNull();
        (await Resolve(store, finalTicker, finalAt))?.SecurityId.Should().Be(securityId);

        var history = await eventStore.LoadAsync(securityId);
        history.Select(evt => evt.EventType).Should().Equal("SecurityCreated", "TermsAmended", "TermsAmended", "TermsAmended");
    }

    private static Task<SecurityProjectionRecord?> Resolve(PostgresSecurityMasterStore store, string ticker, DateTimeOffset asOf)
        => store.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, ticker, null, asOf, includeInactive: false);
}
