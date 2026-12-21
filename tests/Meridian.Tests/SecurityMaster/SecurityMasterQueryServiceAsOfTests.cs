using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Verifies stored event/revision timestamp eligibility. These queries read retained rows now;
/// their timestamp cutoff does not assert historical transaction visibility or commit ordering.
/// </summary>
public sealed class SecurityMasterQueryServiceAsOfTests
{
    private static readonly DateTimeOffset T0 = new(2025, 1, 15, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TradingParameters_RespectRecordingAndEffectiveBoundaries_WithoutCurrentLeakage()
    {
        var id = Guid.NewGuid();
        var events = Substitute.For<ISecurityMasterEventStore>();
        SecurityMasterEventEnvelope Change(int version, int recorded, int? valid, decimal? tick, int lot)
        {
            var projection = MakeProjection(id, "ACME", version) with
            {
                CommonTerms = JsonSerializer.SerializeToElement(new
                {
                    displayName = "ACME",
                    currency = "USD",
                    tickSize = tick,
                    lotSize = lot,
                    roundLotSize = 100
                })
            };
            return MakeEnvelope(id, version, T0.AddDays(recorded), "ACME") with
            {
                Payload = JsonSerializer.SerializeToElement(projection, Meridian.Core.Serialization.SecurityMasterJsonContext.Default.SecurityProjectionRecord),
                Metadata = JsonSerializer.SerializeToElement(new { validFrom = valid.HasValue ? T0.AddDays(valid.Value) : (DateTimeOffset?)null })
            };
        }

        SecurityMasterEventEnvelope[] stream =
        [
            Change(1, 0, null, 0.01m, 1), // legacy event
            Change(2, 1, 4, 0.05m, 5), // announced in advance
            Change(3, 2, 1, 0.02m, 2), // backdated, only known on day two
            Change(4, 4, 4, 0.10m, 10), // same activation and valid-from as v2
            Change(5, 5, 1, 0.20m, 20), // cannot supersede the day-four period
            Change(6, 6, 4, 0.25m, 25),
            Change(7, 7, 7, null, 30)
        ];
        events.LoadAsync(id, Arg.Any<CancellationToken>()).Returns(stream);
        var service = CreateService(events, MakeProjection(id, "Latest"));
        var history = await service.GetTradingParameterHistoryAsync(id, T0.AddDays(8));
        history.Select(row => row.AsOf).Should().Equal(new[] { 0, 2, 4, 6, 7 }.Select(day => T0.AddDays(day)));
        history.Select(row => row.TickSize).Should().Equal(0.01m, 0.02m, 0.10m, 0.25m, null);
        history.Select(row => row.LotSize).Should().Equal(1m, 2m, 10m, 25m, 30m);
        history.Should().OnlyContain(row => row.RoundLotSize == 100);
        (await service.GetTradingParameterHistoryAsync(id, T0.AddDays(3))).Should().HaveCount(2);
        foreach (var row in history)
        {
            var at = row.AsOf.ToOffset(TimeSpan.FromHours(-5));
            (await service.GetTradingParametersAsync(id, at)).Should().BeEquivalentTo(row);
            var before = at.AddTicks(-1);
            var expected = history.LastOrDefault(r => r.AsOf <= before);
            var actual = await service.GetTradingParametersAsync(id, before);
            actual.Should().BeEquivalentTo(expected is null ? null : expected with { AsOf = before });
        }
    }

    [Fact]
    public async Task TradingParameters_ProjectionOnly_IsAvailableForLiveExecutionOnly()
    {
        var id = Guid.NewGuid();
        var store = Substitute.For<ISecurityMasterStore>();
        var events = Substitute.For<ISecurityMasterEventStore>();
        events.LoadAsync(id, Arg.Any<CancellationToken>()).Returns(Array.Empty<SecurityMasterEventEnvelope>());
        store.GetDetailAsync(id, Arg.Any<CancellationToken>()).Returns(SecurityMasterMapping.ToDetail(MakeProjection(id, "ACME") with
        {
            CommonTerms = JsonSerializer.SerializeToElement(new { priceIncrement = 0.05m, minimumTradeIncrement = 10m })
        }));
        var service = new SecurityMasterQueryService(events, store,
            new SecurityMasterAggregateRebuilder(events, Substitute.For<ISecurityMasterSnapshotStore>()));
        (await service.GetTradingParametersAsync(id, T0)).Should().BeNull();
        (await service.GetTradingParameterHistoryAsync(id, T0)).Should().BeEmpty();
        var live = await service.GetCurrentTradingParametersAsync(id);
        live!.TickSize.Should().Be(0.05m);
        live.LotSize.Should().Be(10m);
    }

    [Fact]
    public async Task GetByIdAsOfAsync_ReturnsTermsFromTimestampEligibleEvents()
    {
        var securityId = Guid.NewGuid();
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadAsync(securityId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            MakeEnvelope(securityId, version: 1, timestamp: T0, displayName: "Acme Corp"),
            MakeEnvelope(securityId, version: 2, timestamp: T0.AddDays(5), displayName: "Acme Corporation")
        });
        var service = CreateService(eventStore, currentProjection: null);

        var asOfBetween = await service.GetByIdAsOfAsync(securityId, T0.AddDays(2));
        var asOfLatest = await service.GetByIdAsOfAsync(securityId, T0.AddDays(10));

        asOfBetween.Should().NotBeNull();
        asOfBetween!.DisplayName.Should().Be("Acme Corp");
        asOfLatest.Should().NotBeNull();
        asOfLatest!.DisplayName.Should().Be("Acme Corporation");
    }

    [Fact]
    public async Task GetByIdAsOfAsync_ReturnsNull_BeforeFirstRecordedEvent()
    {
        var securityId = Guid.NewGuid();
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadAsync(securityId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            MakeEnvelope(securityId, version: 1, timestamp: T0, displayName: "Acme Corp")
        });
        var service = CreateService(eventStore, currentProjection: null);

        var detail = await service.GetByIdAsOfAsync(securityId, T0.AddDays(-1));

        detail.Should().BeNull();
    }

    [Fact]
    public async Task GetByIdAsOfAsync_FallsBackToCurrentProjection_WhenSecurityHasNoEventHistory()
    {
        var securityId = Guid.NewGuid();
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<SecurityMasterEventEnvelope>());
        var current = MakeProjection(securityId, "Projection Only Corp");
        var service = CreateService(eventStore, current);

        var detail = await service.GetByIdAsOfAsync(securityId, T0);

        detail.Should().NotBeNull();
        detail!.DisplayName.Should().Be("Projection Only Corp");
    }

    [Fact]
    public async Task GetByIdAsOfAsync_CompatibilityReadAttachesCurrentAliasesToRecordedTerms()
    {
        var securityId = Guid.NewGuid();
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadAsync(securityId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            MakeEnvelope(securityId, version: 1, timestamp: T0, displayName: "Recorded Name")
        });
        var currentAlias = MakeAlias(securityId, "RECORDED-LATER", T0.AddDays(10), T0.AddDays(10), null, true);
        var service = CreateService(eventStore, MakeProjection(securityId, "Current Name") with { Aliases = [currentAlias] });

        var detail = await service.GetByIdAsOfAsync(securityId, T0.AddDays(1));

        detail!.DisplayName.Should().Be("Recorded Name");
        detail.Aliases.Should().ContainSingle().Which.AliasValue.Should().Be("RECORDED-LATER",
            "this compatibility method retains current alias knowledge while rebuilding recorded terms");
    }

    [Fact]
    public async Task GetRecordedByIdAsOfAsync_DoesNotFallBackToProjectionOnlyCurrentState()
    {
        var securityId = Guid.NewGuid();
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<SecurityMasterEventEnvelope>());
        var service = CreateService(eventStore, MakeProjection(securityId, "Projection Only Corp"));

        var detail = await service.GetRecordedByIdAsOfAsync(securityId, T0);

        detail.Should().BeNull("this retained-event query requires an eligible retained event");
    }

    [Fact]
    public async Task GetRecordedByIdAsOfAsync_AttachesOnlyAliasesRecordedAndEffectiveAtCutoff()
    {
        var securityId = Guid.NewGuid();
        var cutoff = T0.AddDays(2);
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadAsync(securityId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            MakeEnvelope(securityId, version: 1, timestamp: T0, displayName: "Acme Corp")
        });
        var current = MakeProjection(securityId, "Acme Corporation") with
        {
            Aliases =
            [
                MakeAlias(securityId, "ACTIVE", T0, T0, null, isEnabled: true),
                MakeAlias(securityId, "DISABLED", T0, T0, null, isEnabled: false),
                MakeAlias(securityId, "RECORDED-LATE", cutoff.AddMinutes(1), T0, null, isEnabled: true),
                MakeAlias(securityId, "VALID-LATE", T0, cutoff.AddMinutes(1), null, isEnabled: true),
                MakeAlias(securityId, "EXPIRED", T0, T0, cutoff, isEnabled: true)
            ]
        };
        var service = CreateService(eventStore, current);

        var detail = await service.GetRecordedByIdAsOfAsync(securityId, cutoff);

        detail.Should().NotBeNull();
        detail!.Aliases.Select(static alias => alias.AliasValue)
            .Should().Equal("ACTIVE", "DISABLED");
        detail.Aliases.Single(static alias => alias.AliasValue == "DISABLED")
            .IsEnabled.Should().BeFalse("historical filtering must preserve alias enabled semantics");
    }

    [Fact]
    public async Task GetRecordedByIdAsOfAsync_ReportsAliasRevisionRecordedAtCutoff_NotCurrentCorrection()
    {
        var securityId = Guid.NewGuid();
        var cutoff = T0.AddDays(2);
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadAsync(securityId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            MakeEnvelope(securityId, version: 1, timestamp: T0, displayName: "Acme Corp")
        });
        var recorded = MakeAlias(securityId, "ACME.O", T0, T0, null, isEnabled: true);
        var corrected = recorded with { AliasValue = "ACME.OQ", Reason = "corrected after cutoff" };
        var store = Substitute.For<ISecurityMasterStore>();
        store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(MakeProjection(securityId, "Acme Corporation") with { Aliases = [corrected] });
        store.GetAliasesRecordedAsOfAsync(securityId, cutoff, Arg.Any<CancellationToken>())
            .Returns(new[] { recorded });
        var service = new SecurityMasterQueryService(
            eventStore,
            store,
            new SecurityMasterAggregateRebuilder(eventStore, Substitute.For<ISecurityMasterSnapshotStore>()));

        var detail = await service.GetRecordedByIdAsOfAsync(securityId, cutoff);

        detail.Should().NotBeNull();
        detail!.Aliases.Should().ContainSingle()
            .Which.AliasValue.Should().Be("ACME.O", "a correction recorded after the cutoff must not leak into the view");
    }

    [Fact]
    public async Task GetRecordedByIdAsOfAsync_PreservesRecordedAliases_WhenCurrentProjectionIsAbsent()
    {
        var securityId = Guid.NewGuid();
        var cutoff = T0.AddDays(2);
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadAsync(securityId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            MakeEnvelope(securityId, version: 1, timestamp: T0, displayName: "Retained Security")
        });
        var alias = MakeAlias(securityId, "RETAINED.A", T0, T0, null, true);
        var store = Substitute.For<ISecurityMasterStore>();
        store.GetAliasesRecordedAsOfAsync(securityId, cutoff, Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<SecurityAliasDto>)[alias]);
        var service = new SecurityMasterQueryService(eventStore, store,
            new SecurityMasterAggregateRebuilder(eventStore, Substitute.For<ISecurityMasterSnapshotStore>()));

        var detail = await service.GetRecordedByIdAsOfAsync(securityId, cutoff);

        detail.Should().NotBeNull();
        detail!.Aliases.Should().ContainSingle().Which.AliasValue.Should().Be("RETAINED.A");
        await store.DidNotReceive().GetProjectionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetByIdentifierAsync_WithAsOf_ReturnsAsOfTerms_NotCurrentProjection()
    {
        // Acceptance criterion for point-in-time reads: an identifier lookup with an explicit
        // asOf must not resolve the ID historically and then hand back today's terms.
        var securityId = Guid.NewGuid();
        var current = MakeProjection(securityId, "Acme Corporation");
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadAsync(securityId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            MakeEnvelope(securityId, version: 1, timestamp: T0, displayName: "Acme Corp"),
            MakeEnvelope(securityId, version: 2, timestamp: T0.AddDays(5), displayName: "Acme Corporation")
        });
        var store = Substitute.For<ISecurityMasterStore>();
        store.GetByIdentifierAsync(
                Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<DateTimeOffset>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(current);
        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        var service = new SecurityMasterQueryService(
            eventStore, store, new SecurityMasterAggregateRebuilder(eventStore, snapshotStore));

        var historical = await service.GetByIdentifierAsync(
            SecurityIdentifierKind.Ticker, "ACME", null, asOfUtc: T0.AddDays(2));
        var currentDetail = await service.GetByIdentifierAsync(
            SecurityIdentifierKind.Ticker, "ACME", null);

        historical.Should().NotBeNull();
        historical!.DisplayName.Should().Be("Acme Corp");
        currentDetail.Should().NotBeNull();
        currentDetail!.DisplayName.Should().Be("Acme Corporation");
    }

    [Fact]
    public async Task GetReportingReferenceByIdentifierAsOfAsync_FreezesDetailAndEconomicDefinitionFromSameEvent()
    {
        var securityId = Guid.NewGuid();
        var current = MakeProjection(securityId, "Acme Corporation", version: 2);
        var historicalEvent = MakeEnvelope(
            securityId,
            version: 1,
            timestamp: T0,
            displayName: "Acme Corp");
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadAsync(securityId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            historicalEvent,
            MakeEnvelope(
                securityId,
                version: 2,
                timestamp: T0.AddDays(5),
                displayName: "Acme Corporation")
        });
        var store = Substitute.For<ISecurityMasterStore>();
        store.GetByIdentifierAsync(
                SecurityIdentifierKind.Ticker,
                "ACME",
                null,
                Arg.Any<DateTimeOffset>(),
                true,
                Arg.Any<CancellationToken>())
            .Returns(current);
        store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>()).Returns(current);
        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        var service = new SecurityMasterQueryService(
            eventStore,
            store,
            new SecurityMasterAggregateRebuilder(eventStore, snapshotStore));

        var reference = await service.GetReportingReferenceByIdentifierAsOfAsync(
            SecurityIdentifierKind.Ticker,
            "ACME",
            null,
            T0.AddDays(2));

        reference.Should().NotBeNull();
        reference!.Detail.DisplayName.Should().Be("Acme Corp");
        reference.EconomicDefinition.Should().NotBeNull();
        reference.EconomicDefinition!.DisplayName.Should().Be("Acme Corp");
        reference.EconomicDefinition.Version.Should().Be(1);
        reference.ResolutionMode.Should().Be(SecurityMasterReportingResolutionMode.HistoricalEvent);
        reference.EventGlobalSequence.Should().Be(historicalEvent.GlobalSequence);
        reference.EventStreamVersion.Should().Be(1);
        reference.EventTimestamp.Should().Be(T0);
    }

    [Fact]
    public async Task GetReportingReferenceByIdentifierAsOfAsync_LabelsProjectionOnlyFallbackAsNonHistorical()
    {
        var securityId = Guid.NewGuid();
        var current = MakeProjection(securityId, "Projection Only Corp");
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<SecurityMasterEventEnvelope>());
        var store = Substitute.For<ISecurityMasterStore>();
        store.GetByIdentifierAsync(
                SecurityIdentifierKind.Ticker,
                "ACME",
                null,
                Arg.Any<DateTimeOffset>(),
                true,
                Arg.Any<CancellationToken>())
            .Returns(current);
        store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>()).Returns(current);
        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        var service = new SecurityMasterQueryService(
            eventStore,
            store,
            new SecurityMasterAggregateRebuilder(eventStore, snapshotStore));

        var reference = await service.GetReportingReferenceByIdentifierAsOfAsync(
            SecurityIdentifierKind.Ticker,
            "ACME",
            null,
            T0);

        reference.Should().NotBeNull();
        reference!.Detail.DisplayName.Should().Be("Projection Only Corp");
        reference.EconomicDefinition.Should().NotBeNull();
        reference.ResolutionMode.Should().Be(
            SecurityMasterReportingResolutionMode.CurrentProjectionFallback);
        reference.EventGlobalSequence.Should().BeNull();
    }

    [Fact]
    public async Task GetByIdentifierAsync_WithAsOf_FallsBackToStableIdentity_WhenIdentifierRowPostdatesAsOf()
    {
        // The CUSIP identity was backfilled after the security already existed, so its recorded
        // ValidFrom postdates the requested as-of even though the security was live then. The
        // point-in-time lookup should still resolve the (stable) identity and return the terms as
        // recorded at that time, instead of returning null.
        var securityId = Guid.NewGuid();
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadAsync(securityId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            MakeEnvelope(securityId, version: 1, timestamp: T0, displayName: "Acme Corp")
        });

        var record = MakeProjection(securityId, "Acme Corporation") with
        {
            Identifiers = new[]
            {
                new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "ACME", true, T0.AddDays(-10), null, null),
                new SecurityIdentifierDto(SecurityIdentifierKind.Cusip, "037833100", false, T0.AddDays(10), null, null)
            }
        };
        var store = Substitute.For<ISecurityMasterStore>();
        store.LoadAllAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SecurityProjectionRecord>>(new[] { record }));
        // Leaving store.GetByIdentifierAsync unconfigured makes the exact-match passes return null,
        // forcing the in-memory universe scan and then the as-of identity fallback.
        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        var service = new SecurityMasterQueryService(
            eventStore, store, new SecurityMasterAggregateRebuilder(eventStore, snapshotStore));

        var historical = await service.GetByIdentifierAsync(
            SecurityIdentifierKind.Cusip, "037833100", null, asOfUtc: T0.AddDays(2));

        historical.Should().NotBeNull();
        historical!.SecurityId.Should().Be(securityId);
        historical.DisplayName.Should().Be("Acme Corp");
    }

    private static SecurityMasterQueryService CreateService(
        ISecurityMasterEventStore eventStore,
        SecurityProjectionRecord? currentProjection)
    {
        var store = Substitute.For<ISecurityMasterStore>();
        store.GetProjectionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(currentProjection);
        // Each alias here has a single revision recorded at its creation time.
        store.GetAliasesRecordedAsOfAsync(Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => (IReadOnlyList<SecurityAliasDto>)(currentProjection?.Aliases ?? [])
                .Where(alias => alias.CreatedAt <= callInfo.ArgAt<DateTimeOffset>(1))
                .ToArray());
        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        return new SecurityMasterQueryService(
            eventStore, store, new SecurityMasterAggregateRebuilder(eventStore, snapshotStore));
    }

    private static SecurityMasterEventEnvelope MakeEnvelope(
        Guid securityId, long version, DateTimeOffset timestamp, string displayName)
        => new(
            GlobalSequence: version,
            SecurityId: securityId,
            StreamVersion: version,
            EventType: "SecAmended",
            EventTimestamp: timestamp,
            Actor: "test",
            CorrelationId: null,
            CausationId: null,
            Payload: JsonSerializer.SerializeToElement(
                MakeProjection(securityId, displayName, version),
                Meridian.Core.Serialization.SecurityMasterJsonContext.Default.SecurityProjectionRecord),
            Metadata: JsonSerializer.SerializeToElement(new { }));

    private static SecurityProjectionRecord MakeProjection(
        Guid securityId, string displayName, long version = 7)
        => new(
            SecurityId: securityId,
            AssetClass: "Equity",
            Status: SecurityStatusDto.Active,
            DisplayName: displayName,
            Currency: "USD",
            PrimaryIdentifierKind: "Ticker",
            PrimaryIdentifierValue: "ACME",
            CommonTerms: JsonSerializer.SerializeToElement(new
            {
                displayName,
                currency = "USD",
                exchange = "XNYS"
            }),
            AssetSpecificTerms: JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                shareClass = "Common",
                classification = "Common"
            }),
            Provenance: JsonSerializer.SerializeToElement(new
            {
                sourceSystem = "test",
                updatedBy = "codex",
                asOf = T0
            }),
            Version: version,
            EffectiveFrom: T0.AddDays(-10),
            EffectiveTo: null,
            Identifiers: new[]
            {
                new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "ACME", true, T0.AddDays(-10), null, null)
            },
            Aliases: Array.Empty<SecurityAliasDto>());

    private static SecurityAliasDto MakeAlias(
        Guid securityId,
        string value,
        DateTimeOffset createdAt,
        DateTimeOffset validFrom,
        DateTimeOffset? validTo,
        bool isEnabled)
        => new(
            Guid.NewGuid(),
            securityId,
            "Ticker",
            value,
            Provider: null,
            SecurityAliasScope.Operations,
            Reason: "test",
            CreatedBy: "test",
            createdAt,
            validFrom,
            validTo,
            isEnabled);
}
