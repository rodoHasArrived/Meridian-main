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
/// Primary-identifier rotation (integrity plan slice 2a, review Priority 2 step 1) through the real
/// <see cref="SecurityMasterService"/> amend path and the F# domain, not a mocked command service.
/// Before the rotation rule, the domain refused to expire a primary ticker, so every ticker change on
/// a security whose ticker was its primary identifier failed with primary_identifier_expiry_forbidden.
/// </summary>
public sealed partial class SecurityMasterServiceSnapshotTests
{
    private static readonly DateTimeOffset RotationListedAt = new(2026, 1, 5, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset RotationRenamedAt = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TickerChange_RotatesThePrimaryTicker_KeepingTheSecurityId()
    {
        var (_, tickerChanges, created) = await CreateRotationHarness("ABC");
        var securityId = created.SecurityId;

        var renamed = await tickerChanges.RecordAsync(new RecordTickerChangeRequest(
            securityId, "ABC", "XYZ", RotationRenamedAt, "symbology-steward", "Ticker change ABC -> XYZ."));

        renamed.SecurityId.Should().Be(securityId, "a rename keeps the security's identity");
        renamed.Version.Should().Be(2);
        renamed.Identifiers.Should().ContainSingle(identifier =>
            identifier.Kind == SecurityIdentifierKind.Ticker && identifier.Value == "ABC"
            && identifier.IsPrimary && identifier.ValidTo == RotationRenamedAt);
        renamed.Identifiers.Should().ContainSingle(identifier =>
            identifier.Kind == SecurityIdentifierKind.Ticker && identifier.Value == "XYZ"
            && identifier.IsPrimary && identifier.ValidFrom == RotationRenamedAt && identifier.ValidTo == null);
        PrimaryTickerAt(renamed, RotationRenamedAt.AddDays(-1)).Should().Be("ABC");
        PrimaryTickerAt(renamed, RotationRenamedAt).Should().Be("XYZ");
    }

    [Fact]
    public async Task AmendThatExpiresThePrimaryWithoutAReplacement_IsStillRefused()
    {
        var (service, _, created) = await CreateRotationHarness("DEF");
        var primary = created.Identifiers.Single(identifier => identifier.IsPrimary);

        var act = () => service.AmendTermsAsync(new AmendSecurityTermsRequest(
            created.SecurityId, created.Version, null, null,
            IdentifiersToAdd: [],
            IdentifiersToExpire: [primary with { ValidTo = RotationRenamedAt }],
            EffectiveFrom: RotationRenamedAt,
            SourceSystem: "test", UpdatedBy: "codex", SourceRecordId: null, Reason: "expire without replacement"));

        await act.Should().ThrowAsync<Exception>().WithMessage("*primary*");
    }

    private static string? PrimaryTickerAt(SecurityDetailDto detail, DateTimeOffset asOf)
        => detail.Identifiers
            .Where(identifier => identifier.IsPrimary && identifier.Kind == SecurityIdentifierKind.Ticker
                && identifier.ValidFrom <= asOf && (identifier.ValidTo is null || identifier.ValidTo > asOf))
            .Select(identifier => identifier.Value)
            .SingleOrDefault();

    private static async Task<(SecurityMasterService Service, SecurityMasterTickerChangeService TickerChanges, SecurityDetailDto Created)>
        CreateRotationHarness(string ticker)
    {
        var securityId = Guid.NewGuid();
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        var store = CreateDurableProjectionStore();
        var service = new SecurityMasterService(
            eventStore,
            snapshotStore,
            store,
            new SecurityMasterAggregateRebuilder(eventStore, snapshotStore),
            new SecurityMasterOptions { SnapshotIntervalVersions = 50, ResolveInactiveByDefault = true },
            NullLogger<SecurityMasterService>.Instance);

        var created = await service.CreateAsync(new CreateSecurityRequest(
            securityId,
            "Equity",
            JsonSerializer.SerializeToElement(new { displayName = $"{ticker} Common", currency = "USD" }),
            JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
            [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, ticker, true, RotationListedAt, null, null)],
            RotationListedAt,
            "test",
            "codex",
            null,
            "create"));

        // The ticker-change service reads the current record through the query side; answer with the
        // created record so the amend runs against the real aggregate and the F# domain.
        var queryService = Substitute.For<ContractSecurityMasterQueryService>();
        queryService.GetByIdAsync(securityId, Arg.Any<CancellationToken>()).Returns(created);
        var tickerChanges = new SecurityMasterTickerChangeService(
            queryService, service, NullLogger<SecurityMasterTickerChangeService>.Instance);
        return (service, tickerChanges, created);
    }
}
