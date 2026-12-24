using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// A retired security keeps its identifiers open: deactivation and a merge do not end them, and nobody can
/// end them afterwards. Its claim must still stop where the security did.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TickerOwnershipEndedOwnerPostgresTests : IClassFixture<SecurityMasterDatabaseFixture>, IDisposable
{
    private static readonly DateTimeOffset Listed = new(2010, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Retired = new(2015, 6, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reissued = new(2018, 3, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly PostgresSecurityMasterStore _store;
    private readonly PostgresSecurityMasterRedirectStore _redirects;
    private readonly SecurityMasterService _writer;
    private readonly SecurityMasterQueryService _query;
    private readonly SecurityResolver _resolver;
    private readonly string _ticker = "K" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

    public TickerOwnershipEndedOwnerPostgresTests(SecurityMasterDatabaseFixture fixture)
    {
        var events = new PostgresSecurityMasterEventStore(fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshots = new PostgresSecurityMasterSnapshotStore(fixture.Options);
        _store = new(fixture.Options);
        _redirects = new(fixture.Options);
        var rebuilder = new SecurityMasterAggregateRebuilder(events, snapshots);
        _writer = new(events, snapshots, _store, rebuilder, fixture.Options, NullLogger<SecurityMasterService>.Instance);
        _query = new(events, _store, rebuilder);
        _resolver = new(_store, _redirects);
    }

    public void Dispose() => _writer.Dispose();

    [SecurityMasterDatabaseFact]
    public async Task DeactivatedOwner_StopsClaimingItsOpenTicker_WhenTheSecurityEnded()
    {
        var retired = await CreateAsync(Listed, tickerIsPrimary: true);
        await _writer.DeactivateAsync(new(retired, 1, Retired, "test", "steward", null, "delisted"));

        // Alone, it is still the security the ticker named, so an order is refused as inactive, not as unknown.
        (await OwnersAsync(Reissued, Reissued)).Should().Equal(new SecurityIdentityClaim(retired, false));
        (await OrderGateAsync()).Reason.Should().Contain("no longer active");

        var current = await CreateAsync(Reissued, tickerIsPrimary: false);

        (await OwnersAsync(Reissued, DateTimeOffset.UtcNow)).Should().Equal(new SecurityIdentityClaim(current, true));
        (await OwnersAsync(Listed, Retired.AddDays(-1))).Should().Equal(new SecurityIdentityClaim(retired, false));
        // Between the two nobody is recorded. The retired one is not the answer once the ticker went to another.
        (await OwnersAsync(Retired.AddDays(1), Reissued.AddDays(-1))).Should().BeEmpty();
        (await _resolver.ResolveCanonicalAsync(new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, _ticker, null, Reissued.AddDays(-1)))).Status
            .Should().Be(SecurityResolutionStatus.NotFound);
        (await OwnersAsync(Retired.AddDays(-1), Reissued)).Select(claim => claim.SecurityId).Should().BeEquivalentTo([retired, current]);
        (await OrderGateAsync()).SecurityId.Should().Be(current);
        (await _query.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, _ticker, null, default, DateTimeOffset.UtcNow))!.SecurityId.Should().Be(current);
        var everyStatus = await _resolver.ResolveCanonicalAsync(new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, _ticker, null, DateTimeOffset.UtcNow));
        everyStatus.Should().BeEquivalentTo(new { Status = SecurityResolutionStatus.Resolved, SecurityId = (Guid?)current });
        (await _store.FindSecurityIdsByIdentifierAsync(SecurityIdentifierKind.Ticker, _ticker, DateTimeOffset.UtcNow, includeInactive: true)).Should().Equal(current);
        // Ignoring dates, both held it: the importer must still ask which one a row means.
        (await _store.FindIdentityClaimsAsync(SecurityIdentifierKind.Ticker, _ticker, null, DateTimeOffset.UtcNow, ignoreValidityWindow: true)).Should().HaveCount(2);
    }

    [SecurityMasterDatabaseFact]
    public async Task MergedDuplicates_AreOneOwner_ForEveryDate()
    {
        var duplicate = await CreateAsync(Listed, tickerIsPrimary: true);
        var survivor = await CreateAsync(Listed, tickerIsPrimary: false);
        (await OwnersAsync(Listed, DateTimeOffset.UtcNow)).Should().HaveCount(2, "nobody has said they are one security yet");

        await new SecurityMasterMergeService(_writer, _store, _redirects, NullLogger<SecurityMasterMergeService>.Instance)
            .MergeAsync(new(duplicate, survivor, 1, "ops", "loaded twice"));

        foreach (var (from, through) in new[] { (Listed, Retired), (Reissued, DateTimeOffset.UtcNow), (DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1)) })
        {
            (await OwnersAsync(from, through)).Should().Equal(new SecurityIdentityClaim(survivor, true));
            (await _query.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, _ticker, null, default, through.AddYears(20)))!.SecurityId.Should().Be(survivor);
            foreach (var activeOnly in new[] { true, false })
            {
                (await _resolver.ResolveCanonicalAsync(new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, _ticker, null, from, activeOnly)))
                    .Should().BeEquivalentTo(new { Status = SecurityResolutionStatus.Resolved, SecurityId = (Guid?)survivor });
            }
        }

        (await _store.FindIdentityClaimsAsync(SecurityIdentifierKind.Ticker, _ticker, null, DateTimeOffset.UtcNow, ignoreValidityWindow: true))
            .Should().Equal(new SecurityIdentityClaim(survivor, true));
    }

    private async Task<IReadOnlyList<SecurityIdentityClaim>> OwnersAsync(DateTimeOffset from, DateTimeOffset through)
        => (await _query.FindTickerOwnersAsync(_ticker, from, through))!;

    private Task<SecurityMasterGateResult> OrderGateAsync()
        => new SecurityMasterGate(_resolver, NullLogger<SecurityMasterGate>.Instance).CheckAsync(_ticker);

    // Only one security may carry a value as its primary identifier, so the second holds it as a secondary one.
    private async Task<Guid> CreateAsync(DateTimeOffset from, bool tickerIsPrimary)
    {
        var id = Guid.NewGuid();
        SecurityIdentifierDto ticker = new(SecurityIdentifierKind.Ticker, _ticker, tickerIsPrimary, from);
        await _writer.CreateAsync(new(id, "Equity", JsonSerializer.SerializeToElement(new { displayName = _ticker, currency = "USD" }),
            JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
            tickerIsPrimary ? [ticker] : [new(SecurityIdentifierKind.InternalCode, id.ToString("N"), true, from), ticker],
            from, "test", "steward", null, null));
        return id;
    }
}
