using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Integration")]
public sealed class TickerOwnershipPostgresTests(SecurityMasterDatabaseFixture fixture) : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public async Task Window_FindsTemporaryOwnerBetweenIdenticalEndpoints_AndHonorsExclusiveExpiry()
    {
        var events = new PostgresSecurityMasterEventStore(fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshots = new PostgresSecurityMasterSnapshotStore(fixture.Options);
        var store = new PostgresSecurityMasterStore(fixture.Options);
        var rebuilder = new SecurityMasterAggregateRebuilder(events, snapshots);
        using var master = new SecurityMasterService(events, snapshots, store, rebuilder, fixture.Options,
            NullLogger<SecurityMasterService>.Instance);
        ISecurityIdentityQueryService reader = new SecurityMasterQueryService(events, store, rebuilder);
        var start = new DateTimeOffset(2024, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var transfer = start.AddHours(15);
        var restored = transfer.AddMinutes(5);
        var original = Guid.NewGuid();
        var temporary = Guid.NewGuid();

        Task<SecurityDetailDto> Create(Guid id, string code, params SecurityIdentifierDto[] tickers)
            => master.CreateAsync(new CreateSecurityRequest(id, "Equity",
                JsonSerializer.SerializeToElement(new { displayName = code, currency = "USD" }),
                JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
                [new(SecurityIdentifierKind.InternalCode, code, true, start), .. tickers],
                start, "fixture", "steward", null, null));

        Task Alias(Guid id, string provider, DateTimeOffset from, DateTimeOffset? to, bool enabled = true)
            => store.UpsertAliasAsync(new SecurityAliasDto(Guid.NewGuid(), id, "Ticker", "ABC", provider,
                SecurityAliasScope.Collector, "ticker history", "steward", DateTimeOffset.UtcNow, from, to, enabled));

        await Create(original, "FIRST", new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "ABC", false, start, transfer, "polygon"));
        await Create(temporary, "SECOND");
        await Alias(original, "alternate", restored, null);
        await Alias(temporary, "vendor", transfer, restored);
        await Alias(temporary, "disabled", start, null, enabled: false);

        async Task<Guid[]> Owners(DateTimeOffset from, DateTimeOffset through)
            => (await reader.FindTickerOwnersAsync(" abc ", from, through))!.Select(claim => claim.SecurityId).ToArray();

        (await Owners(start, transfer.AddTicks(-10))).Should().Equal(original);
        (await Owners(transfer, transfer)).Should().Equal(temporary);
        (await Owners(restored, start.AddDays(1))).Should().Equal(original);
        (await Owners(start, transfer)).Should().BeEquivalentTo(new[] { original, temporary });
        (await Owners(start, start.AddDays(1))).Should().BeEquivalentTo(new[] { original, temporary });
        (await Owners(start.AddDays(-1), start.AddTicks(-10))).Should().BeEmpty();
        (await store.FindIdentityClaimsAsync(SecurityIdentifierKind.Ticker, "ABC", null, restored))
            .Should().ContainSingle().Which.SecurityId.Should().Be(original);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Owners(restored, transfer));
    }
}
