using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Integration")]
public sealed class SecurityProviderIdentityPostgresTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public async Task ExplicitProvider_CannotSelectOneOfTwoActiveClaimsOrFallThroughToAnotherSource()
    {
        var options = fixture.Options;
        var store = new PostgresSecurityMasterStore(options);
        var events = new PostgresSecurityMasterEventStore(options);
        var snapshots = new PostgresSecurityMasterSnapshotStore(options);
        var rebuilder = new SecurityMasterAggregateRebuilder(events, snapshots);
        using var writer = new SecurityMasterService(events, snapshots, store, rebuilder, options, NullLogger<SecurityMasterService>.Instance);
        var query = new SecurityMasterQueryService(events, store, rebuilder);
        var resolver = new SecurityResolver(store);
        var from = DateTimeOffset.UtcNow.AddDays(-2);
        const string symbol = "DUPLIC";
        const SecurityIdentifierKind kind = SecurityIdentifierKind.Ticker;
        var first = await AddListingAsync(symbol, "XNAS");
        var second = await AddListingAsync("OTHER", "ARCX");
        var request = new ResolveSecurityRequest(kind, symbol, " xNaS ", null, ActiveOnly: true);
        (await resolver.ResolveAsync(request)).Should().Be(first);
        (await query.GetByIdentifierAsync(kind, symbol, "xnas"))!.SecurityId.Should().Be(first);
        using var assertions = new AssertionScope();
        (await query.GetByIdentifierAsync(kind, symbol, "UNKNOWN")).Should().BeNull("an explicit source cannot borrow another source's identifier");
        (await query.GetByIdentifierAsync(kind, symbol, "UNKNOWN", asOfUtc: DateTimeOffset.UtcNow)).Should().BeNull();

        var alias = new SecurityAliasDto(Guid.NewGuid(), second, "tIcKeR", symbol, "XNAS",
            SecurityAliasScope.Collector, "exchange notice", "feed", DateTimeOffset.UtcNow,
            from.AddHours(1), null, true);
        await store.UpsertAliasAsync(alias);
        var overlap = DateTimeOffset.UtcNow;
        (await resolver.ResolveCanonicalAsync(request)).Status.Should().Be(SecurityResolutionStatus.Ambiguous);
        (await resolver.ResolveAsync(request)).Should().BeNull("the feed reports two owners");
        (await resolver.ResolveAsync(request with { ActiveOnly = false })).Should().BeNull();
        var claims = await store.FindExactIdentityClaimsAsync(kind, symbol, "XNAS", overlap);
        claims.Select(claim => claim.SecurityId).Should().BeEquivalentTo([first, second]);
        var ranked = await store.GetByIdentifierAsync(kind, symbol, "XNAS", overlap, includeInactive: true);
        ranked!.SecurityId.Should().Be(first, "the legacy projection reader ranks an identifier above an alias");
        (await query.GetByIdentifierAsync(kind, symbol, "XNAS")).Should().BeNull();
        (await query.GetByIdentifierAsync(kind, symbol, "XNAS", asOfUtc: overlap)).Should().BeNull();

        await store.UpsertAliasAsync(alias with { ValidTo = DateTimeOffset.UtcNow, Reason = "correct erroneous claim" });
        (await resolver.ResolveAsync(request)).Should().Be(first);
        (await query.GetByIdentifierAsync(kind, symbol, "xnas"))!.SecurityId.Should().Be(first);
        (await resolver.ResolveAsync(request with { AsOfUtc = overlap })).Should().BeNull("the overlap is still part of history");

        // The global ticker remains contested when another feed alone claims the other owner.
        var exchangeAlias = alias with
        {
            AliasId = Guid.NewGuid(),
            Provider = "ARCX",
            ValidFrom = DateTimeOffset.UtcNow,
            Reason = "another source"
        };
        await store.UpsertAliasAsync(exchangeAlias);
        (await query.GetByIdentifierAsync(kind, symbol, "XNAS"))!.SecurityId.Should().Be(first);
        (await query.GetByIdentifierAsync(kind, symbol, "arcx"))!.SecurityId.Should().Be(second);
        (await query.GetByIdentifierAsync(kind, symbol, null)).Should().BeNull();
        (await resolver.ResolveCanonicalAsync(request)).Status.Should().Be(SecurityResolutionStatus.Ambiguous);

        (await query.GetByIdentifierAsync(kind, symbol, "arcx", asOfUtc: overlap)).Should().BeNull(
            "an explicitly named source cannot backfill a ticker that has had two owners");

        var expiry = DateTimeOffset.UtcNow;
        await store.UpsertAliasAsync(exchangeAlias with { ValidTo = expiry, Reason = "end secondary assignment" });
        (await resolver.ResolveAsync(request with { Provider = "ARCX" })).Should().BeNull();
        (await query.GetByIdentifierAsync(kind, symbol, "ARCX")).Should().BeNull();
        (await query.GetByIdentifierAsync(kind, symbol, "ARCX", asOfUtc: expiry)).Should().BeNull(
            "a half-open assignment cannot be reinstated by specifying a date");
        (await query.GetByIdentifierAsync(kind, symbol, null, asOfUtc: expiry))!.SecurityId.Should().Be(first);

        // One owner throughout history allows a backfill before first entry, never a gap after an exit.
        var stable = exchangeAlias with { AliasId = Guid.NewGuid(), AliasValue = "STABLE", ValidFrom = expiry };
        await store.UpsertAliasAsync(stable);
        (await query.GetByIdentifierAsync(kind, "STABLE", "arcx", asOfUtc: overlap))!.SecurityId.Should().Be(second);
        (await query.GetByIdentifierAsync(kind, "STABLE", null, asOfUtc: overlap))!.SecurityId.Should().Be(second);
        var ended = DateTimeOffset.UtcNow;
        await store.UpsertAliasAsync(stable with { ValidTo = ended, Reason = "end unique assignment" });
        (await query.GetByIdentifierAsync(kind, "STABLE", "arcx", asOfUtc: ended)).Should().BeNull();
        (await query.GetByIdentifierAsync(kind, "STABLE", null, asOfUtc: ended)).Should().BeNull();
        await store.UpsertAliasAsync(stable with { AliasId = Guid.NewGuid(), ValidFrom = DateTimeOffset.UtcNow });
        (await query.GetByIdentifierAsync(kind, "STABLE", "arcx", asOfUtc: ended)).Should().BeNull(
            "a later reassignment to the same security does not fill an explicit gap");
        (await query.GetByIdentifierAsync(kind, "STABLE", null, asOfUtc: ended)).Should().BeNull();
        (await query.GetByIdentifierAsync(kind, "STABLE", null))!.SecurityId.Should().Be(second);

        async Task<Guid> AddListingAsync(string ticker, string provider)
        {
            var id = Guid.NewGuid();
            await writer.CreateAsync(new(id, "Equity",
                JsonSerializer.SerializeToElement(new
                {
                    displayName = ticker,
                    currency = "USD",
                    countryOfRisk = "US",
                    issuerName = ticker,
                    exchange = provider,
                    lotSize = 1,
                    tickSize = 0.01m
                }),
                JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
                [new(kind, ticker, true, from, null, provider)], from, "test", "feed", null, "exchange listing"));
            return id;
        }
    }
}
