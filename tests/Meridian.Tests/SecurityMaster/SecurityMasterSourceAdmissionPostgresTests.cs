using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.Ledger;
using NSubstitute;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Review A2 (owner decisions 2026-11-25: per-source ranking, hold the whole amendment). A lower-ranked
/// source changing a value a higher-ranked source supplied is held: nothing is applied, a conflict is
/// open for the field, and the request is retained for governed replay.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SecurityMasterSourceAdmissionPostgresTests : IClassFixture<SecurityMasterDatabaseFixture>
{
    private readonly SecurityMasterDatabaseFixture _fixture;

    public SecurityMasterSourceAdmissionPostgresTests(SecurityMasterDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SecurityMasterDatabaseFact]
    public async Task DirectCorrection_UsesEffectivePeriodAndOpensOneDurableClosedPeriodCase()
    {
        var (service, _, _, _) = Compose(["Bloomberg"]);
        var securityId = await CreateEquityAsync(service, "Bloomberg", countryOfRisk: "US");
        var effective = DateTimeOffset.UtcNow.AddHours(-12);
        await service.AmendTermsAsync(CountryAmendment(securityId, 1, "Bloomberg", "DE") with { EffectiveFrom = effective });
        var outbox = new PostgresSecurityMasterChangeOutbox(_fixture.Options);
        var cases = new PostgresSecurityMasterExceptionCaseStore(_fixture.Options);
        var events = new PostgresSecurityMasterEventStore(_fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var ledger = Substitute.For<ILedgerJournalStore>();
        var book = Guid.NewGuid();
        ledger.ListLedgerBookIdsHoldingSecurityAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<Guid>>([book]));
        var locks = Substitute.For<ILedgerPeriodLockReader>();
        var day = DateOnly.FromDateTime(effective.UtcDateTime);
        locks.GetPeriodStatusAsync(book, day, Arg.Any<CancellationToken>()).Returns(LedgerPeriodStatusDto.HardClosed);
        var periods = new PeriodAwareRestatementResolver(locks, new IndeterminateRestatementCandidateResolver(),
            NullLogger<PeriodAwareRestatementResolver>.Instance, new SecurityMasterValidTimeQuery(events));
        var dispatcher = new SecurityMasterChangeDispatcher(outbox, events, ledger, periods, cases,
            NullLogger<SecurityMasterChangeDispatcher>.Instance);
        var backlog = await outbox.ReadBacklogAsync();
        backlog.Undecided.Should().BeGreaterThanOrEqualTo(2);
        backlog.OldestUndecidedAgeSeconds.Should().BeGreaterThanOrEqualTo(0);

        await dispatcher.DispatchAsync();
        await dispatcher.DispatchAsync();

        var changes = await outbox.ListAsync(securityId);
        changes.Should().OnlyContain(row => row.ProcessedAt != null);
        var correction = changes.Single(row => row.StreamVersion == 2);
        using var evidence = JsonDocument.Parse(correction.RestatementDecisionJson!);
        evidence.RootElement.GetProperty("restatementRequired").GetBoolean().Should().BeTrue();
        evidence.RootElement.GetProperty("governedFrom").GetDateTime().Date.Should().Be(day.ToDateTime(TimeOnly.MinValue));
        var prompts = await cases.FindEventsAsync(securityId, SecurityMasterChangeDispatcher.Category, [correction.ChangeId]);
        prompts.Should().ContainSingle().Which.Detail.Should().NotContain(book.ToString());
        await locks.Received(1).GetPeriodStatusAsync(book, day, Arg.Any<CancellationToken>());
    }

    [SecurityMasterDatabaseFact]
    public async Task ConcurrentRetries_ReuseOneOpenHold_WithoutCollapsingOtherAmendments()
    {
        var (service, _, held, _) = Compose(["Bloomberg", "Polygon"]);
        var securityId = await CreateEquityAsync(service, "Bloomberg", countryOfRisk: "US");
        var request = CountryAmendment(securityId, 1, "Polygon", "GB");

        async Task<Guid> RetryAsync(AmendSecurityTermsRequest input)
        {
            var amend = () => service.AmendTermsAsync(input);
            return (await amend.Should().ThrowAsync<SecurityMasterAmendmentHeldException>()).Which.HeldAmendmentId;
        }

        var ids = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => RetryAsync(request)));
        ids.Distinct().Should().ContainSingle();
        (await RetryAsync(CountryAmendment(securityId, 1, "Polygon", "DE"))).Should().NotBe(ids[0]);
        (await held.ListAsync(securityId, SecurityMasterHeldAmendmentStatus.Held)).Should().HaveCount(2);
        (await held.CloseAsync(ids[0], SecurityMasterHeldAmendmentStatus.Discarded, "reviewer")).Should().BeTrue();
        (await RetryAsync(request)).Should().NotBe(ids[0], "a new review must preserve the earlier decision");
        (await held.ListAsync(securityId, null)).Should().HaveCount(3);
    }

    [SecurityMasterDatabaseFact]
    public async Task SuccessfulReplay_ClosesOnlyTheExactRequestAtTheVersionThatWasHeld()
    {
        var (service, _, held, _) = Compose(["Bloomberg", "Polygon"]);
        var id = await CreateEquityAsync(service, "Bloomberg", "US");
        var request = CountryAmendment(id, 1, "Polygon", "GB");
        var different = request with { EffectiveFrom = request.EffectiveFrom.AddHours(-1) };
        async Task<Guid> HoldAsync(AmendSecurityTermsRequest input)
        {
            var amend = () => service.AmendTermsAsync(input);
            return (await amend.Should().ThrowAsync<SecurityMasterAmendmentHeldException>()).Which.HeldAmendmentId;
        }
        var replayed = await HoldAsync(request);
        var outstanding = await HoldAsync(different);
        var (trusted, _, _, _) = Compose(["Polygon", "Bloomberg"]);
        (await trusted.AmendTermsAsync(request)).Version.Should().Be(2);
        var closed = await held.GetAsync(replayed);
        closed!.Status.Should().Be(SecurityMasterHeldAmendmentStatus.Replayed);
        closed.ClosedBy.Should().Be(request.UpdatedBy);
        (await held.GetAsync(outstanding))!.Status.Should().Be(SecurityMasterHeldAmendmentStatus.Held);
    }

    [SecurityMasterDatabaseFact]
    public async Task LowerRankedSource_ChangingAHigherRankedValue_IsHeldAndNothingIsApplied()
    {
        var (service, store, held, conflicts) = Compose(["Bloomberg", "Polygon"]);
        var securityId = await CreateEquityAsync(service, "Bloomberg", countryOfRisk: "US");

        var amend = () => service.AmendTermsAsync(CountryAmendment(securityId, 1, "Polygon", "GB"));

        var failure = await amend.Should().ThrowAsync<SecurityMasterAmendmentHeldException>();
        failure.Which.DominatedFieldPaths.Should().Contain("CommonTerms.countryOfRisk");

        var projection = await store.GetProjectionAsync(securityId);
        projection!.Version.Should().Be(1, "a held amendment applies nothing");
        SecurityTermReader.ReadString(projection.CommonTerms, "countryOfRisk").Should().Be("US");

        var heldRows = await held.ListAsync(securityId, SecurityMasterHeldAmendmentStatus.Held);
        heldRows.Should().ContainSingle();
        heldRows[0].SourceSystem.Should().Be("Polygon");
        SecurityMasterHeldAmendmentJson.Deserialize(heldRows[0].RequestJson)!.SecurityId.Should().Be(securityId);

        var open = await conflicts.GetOpenConflictsAsync(CancellationToken.None);
        open.Should().Contain(conflict => conflict.SecurityId == securityId
            && conflict.FieldPath == "CommonTerms.countryOfRisk"
            && conflict.ProviderA == "Bloomberg" && conflict.ProviderB == "Polygon");
    }

    [SecurityMasterDatabaseFact]
    public async Task HigherRankedSource_OverwritesALowerRankedValue_AsBefore()
    {
        var (service, store, held, _) = Compose(["Bloomberg", "Polygon"]);
        var securityId = await CreateEquityAsync(service, "Polygon", countryOfRisk: "US");

        await service.AmendTermsAsync(CountryAmendment(securityId, 1, "Bloomberg", "GB"));

        var projection = await store.GetProjectionAsync(securityId);
        SecurityTermReader.ReadString(projection!.CommonTerms, "countryOfRisk").Should().Be("GB");
        (await held.ListAsync(securityId, null)).Should().BeEmpty();
    }

    [SecurityMasterDatabaseFact]
    public async Task UnrankedSource_KeepsApplying()
    {
        var (service, store, _, _) = Compose(["Bloomberg"]);
        var securityId = await CreateEquityAsync(service, "Bloomberg", countryOfRisk: "US");

        await service.AmendTermsAsync(CountryAmendment(securityId, 1, "SomeNewFeed", "GB"));

        var projection = await store.GetProjectionAsync(securityId);
        SecurityTermReader.ReadString(projection!.CommonTerms, "countryOfRisk").Should().Be("GB",
            "an unranked source keeps applying (owner decision)");
    }

    private (SecurityMasterService Service, PostgresSecurityMasterStore Store, ISecurityMasterHeldAmendmentStore Held, PostgresSecurityMasterConflictService Conflicts)
        Compose(IReadOnlyList<string> precedence)
    {
        var eventStore = new PostgresSecurityMasterEventStore(_fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshotStore = new PostgresSecurityMasterSnapshotStore(_fixture.Options);
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var conflicts = new PostgresSecurityMasterConflictService(store, _fixture.Options, NullLogger<PostgresSecurityMasterConflictService>.Instance);
        var held = new PostgresSecurityMasterHeldAmendmentStore(_fixture.Options);
        var service = new SecurityMasterService(
            eventStore,
            snapshotStore,
            store,
            new SecurityMasterAggregateRebuilder(eventStore, snapshotStore),
            _fixture.Options,
            NullLogger<SecurityMasterService>.Instance,
            conflictService: conflicts,
            fieldProvenance: new PostgresSecurityFieldProvenanceStore(_fixture.Options),
            sourceAdmissionPolicy: new SourcePrecedenceAdmissionPolicy(new SecurityMasterWorkbenchOptions { SourcePrecedence = [.. precedence] }),
            heldAmendments: held);
        return (service, store, held, conflicts);
    }

    private static async Task<Guid> CreateEquityAsync(SecurityMasterService service, string source, string countryOfRisk)
    {
        var securityId = Guid.NewGuid();
        var ticker = $"AD{securityId.ToString("N")[..6].ToUpperInvariant()}";
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1);
        await service.CreateAsync(new CreateSecurityRequest(
            securityId,
            "Equity",
            CommonTerms(countryOfRisk),
            JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
            [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, ticker, true, effectiveFrom)],
            effectiveFrom,
            source,
            "feed",
            null,
            "create"));
        return securityId;
    }

    private static AmendSecurityTermsRequest CountryAmendment(Guid securityId, long expectedVersion, string source, string countryOfRisk)
        => new(
            securityId,
            expectedVersion,
            CommonTerms(countryOfRisk),
            null,
            [],
            [],
            DateTimeOffset.UtcNow,
            source,
            "feed",
            null,
            "vendor refresh");

    private static JsonElement CommonTerms(string countryOfRisk)
        => JsonSerializer.SerializeToElement(new
        {
            displayName = "Admission Test Co",
            currency = "USD",
            countryOfRisk,
            issuerName = "Admission Test Co",
            exchange = "XNAS",
            lotSize = 1,
            tickSize = 0.01m
        });
}
