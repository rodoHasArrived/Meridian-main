using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

public sealed class SecurityMasterRecordedIdentifierQueryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly ISecurityMasterEventStore _events = Substitute.For<ISecurityMasterEventStore>();
    private readonly ISecurityMasterStore _store = Substitute.For<ISecurityMasterStore>();

    [Fact]
    public async Task RecordedLookup_UsesEventIdentifiersAndTerms_WithoutCurrentProjectionMembership()
    {
        var id = Guid.NewGuid();
        Retain(Event(id, 1, T0, "OLD", "Original"), Event(id, 2, T0.AddDays(10), "NEW", "Corrected"));
        var service = Service();

        var old = await service.GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, " old ", null, T0.AddDays(1));
        old.Should().NotBeNull();
        old!.DisplayName.Should().Be("Original");
        old.Identifiers.Should().ContainSingle().Which.Value.Should().Be("OLD");
        (await service.GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, "NEW", null, T0.AddDays(1)))
            .Should().BeNull("the correction's stored event timestamp exceeds the cutoff");
        (await service.GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, "NEW", null, T0.AddDays(11)))!
            .DisplayName.Should().Be("Corrected");
        await _store.DidNotReceive().LoadAllAsync(Arg.Any<CancellationToken>());
        await _store.DidNotReceive().GetByIdentifierAsync(Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(),
            Arg.Any<string?>(), Arg.Any<DateTimeOffset>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecordedLookup_AliasCorrectionUsesRecordedRevision_AndSeparateEffectiveTime()
    {
        var id = Guid.NewGuid();
        Retain(Event(id, 1, T0, "PRIMARY"));
        var original = Alias(id, "OLD.A", validTo: T0.AddDays(5));
        var corrected = original with { AliasValue = "NEW.A", ValidTo = null };
        _store.GetAliasesRecordedAsOfAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<SecurityAliasDto>)(call.ArgAt<DateTimeOffset>(1) < T0.AddDays(20)
                ? [original] : [corrected]));
        var service = Service();

        (await service.GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, "OLD.A", null,
            T0.AddDays(10))).Should().BeNull("validity defaults to the recording cutoff");
        var recorded = await service.GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, "OLD.A", null,
            T0.AddDays(10), effectiveAsOfUtc: T0.AddDays(1));
        recorded.Should().NotBeNull();
        recorded!.Aliases.Should().ContainSingle().Which.AliasValue.Should().Be("OLD.A");
        (await service.GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, "NEW.A", null,
            T0.AddDays(10), effectiveAsOfUtc: T0.AddDays(1))).Should().BeNull();
        (await service.GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, "OLD.A", null,
            T0.AddDays(21), effectiveAsOfUtc: T0.AddDays(1))).Should().BeNull();
        (await service.GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, "NEW.A", null,
            T0.AddDays(21), effectiveAsOfUtc: T0.AddDays(1))).Should().NotBeNull();
    }

    [Fact]
    public async Task RecordedLookup_EnforcesIdentifierWindowAndProviderScope_WithoutIdentityFallback()
    {
        var id = Guid.NewGuid();
        Retain(Event(id, 1, T0, "LOCAL", provider: " Vendor ", validTo: T0.AddDays(5)));
        var service = Service();

        (await service.GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, " local ", "vendor",
            T0.AddDays(10), effectiveAsOfUtc: T0.AddDays(1))).Should().NotBeNull();
        (await service.GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, "LOCAL", null,
            T0.AddDays(10), effectiveAsOfUtc: T0.AddDays(1))).Should().BeNull();
        (await service.GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, "LOCAL", "vendor",
            T0.AddDays(10), effectiveAsOfUtc: T0.AddDays(5))).Should().BeNull("valid-to is exclusive");
        (await service.GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, "LOCAL", "vendor",
            T0.AddDays(-1), effectiveAsOfUtc: T0.AddDays(1))).Should().BeNull("the retained event's stored timestamp exceeds this cutoff");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordedLookup_RefusesMultipleSecurityClaims_RegardlessOfEnumerationOrder(bool reverse)
    {
        var primaryId = Guid.NewGuid();
        var aliasId = Guid.NewGuid();
        var primary = Event(primaryId, 1, T0, "SHARED");
        var alias = Event(aliasId, 1, T0, "OTHER");
        Retain(reverse ? [alias, primary] : [primary, alias]);
        _store.GetAliasesRecordedAsOfAsync(aliasId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<SecurityAliasDto>)[Alias(aliasId, "SHARED")]);

        (await Service().GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, "SHARED", null,
            T0.AddDays(1))).Should().BeNull("a primary flag cannot settle an ambiguous historical identity");
    }

    [Fact]
    public async Task RecordedLookup_DoesNotResolveDisabledOrNotYetRecordedAliases()
    {
        var id = Guid.NewGuid();
        Retain(Event(id, 1, T0, "PRIMARY"));
        _store.GetAliasesRecordedAsOfAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<SecurityAliasDto>)[
                Alias(id, "DISABLED") with { IsEnabled = false },
                Alias(id, "LATE") with { CreatedAt = T0.AddDays(10) }]);

        var service = Service();
        (await service.GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, "DISABLED", null,
            T0.AddDays(1))).Should().BeNull();
        (await service.GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, "LATE", null,
            T0.AddDays(1))).Should().BeNull();
    }

    [Fact]
    public async Task RecordedLookup_TraversesEventPages_AndUsesTheLastRecordedStreamVersion()
    {
        var id = Guid.NewGuid();
        Retain(Enumerable.Range(1, 1001)
            .Select(version => Event(id, version, T0.AddMinutes(version), $"ID-{version}"))
            .ToArray());

        var detail = await Service().GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, "ID-1001", null,
            T0.AddDays(2));
        detail.Should().NotBeNull();
        detail!.Version.Should().Be(1001);
        await _events.Received(1).LoadSinceSequenceAsync(1000, 1000, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Batch_OneSnapshot_PreservesOrderAndAmbiguityAcrossAliasesAndRepeatedKeys()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var cutoff = T0.AddDays(5);
        var effective = T0.AddDays(2);
        var store = Substitute.For<ISecurityMasterStore, IRecordedSecuritySnapshotSource>();
        var snapshots = (IRecordedSecuritySnapshotSource)store;
        var reads = 0;
        async IAsyncEnumerable<(SecurityMasterEventEnvelope, IReadOnlyList<SecurityAliasDto>)> Read()
        {
            reads++;
            await Task.Yield();
            yield return (Event(first, 2, T0, "AB"),
                [Alias(first, "AB"), Alias(first, "OLD", validTo: effective), Alias(first, "ONLY")]);
            yield return (Event(second, 8, cutoff, "CD", "Corrected after effective date", provider: "Vendor"),
                [Alias(second, "AB"), Alias(second, "ONLY") with { IsEnabled = false }]);
        }
        snapshots.SupportsSnapshot(_events).Returns(true);
        snapshots.ReadRecordedStatesAsync(_events, cutoff, Arg.Any<CancellationToken>()).Returns(Read());
        var service = new SecurityMasterQueryService(_events, store,
            new SecurityMasterAggregateRebuilder(_events, Substitute.For<ISecurityMasterSnapshotStore>()));
        RecordedIdentifierLookup[] lookups = [
            new(SecurityIdentifierKind.Ticker, "ab"), new(SecurityIdentifierKind.Ticker, "ONLY"),
            new(SecurityIdentifierKind.Ticker, "old"), new(SecurityIdentifierKind.Ticker, " cd ", " VENDOR "),
            new(SecurityIdentifierKind.Ticker, "AB"), new(SecurityIdentifierKind.Ticker, "CD")];

        var batch = await service.ResolveRecordedIdentifiersAsync(new(cutoff, lookups, effective));

        reads.Should().Be(1);
        batch.EffectiveAsOfUtc.Should().Be(effective);
        batch.RecordedAsOfUtc.Should().Be(cutoff);
        batch.Results.Select(row => row.Lookup).Should().Equal(lookups);
        var rows = batch.Results;
        rows[0].Status.Should().Be(RecordedIdentifierStatus.Ambiguous);
        rows[0].Security.Should().BeNull();
        rows[0].Candidates.Should().Equal(new[] { new RecordedIdentifierCandidate(first, 2), new(second, 8) }.OrderBy(c => c.SecurityId));
        rows[1].Status.Should().Be(RecordedIdentifierStatus.Unique);
        rows[1].Security!.SecurityId.Should().Be(first);
        rows[1].Security!.Aliases.Should().NotContain(a => a.AliasValue == "OLD");
        rows[2].Status.Should().Be(RecordedIdentifierStatus.NoMatch);
        rows[3].Security!.SecurityId.Should().Be(second);
        rows[3].Security!.DisplayName.Should().Be("Corrected after effective date");
        rows[3].Security!.Version.Should().Be(8);
        rows[4].Candidates.Should().Equal(rows[0].Candidates);
        rows[5].Status.Should().Be(RecordedIdentifierStatus.NoMatch);
        _events.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Batch_RejectsInvalidInputCancellationAndMissingSnapshotCapabilityBeforeReplay()
    {
        var lookup = new RecordedIdentifierLookup(SecurityIdentifierKind.Ticker, "AB");
        var valid = new RecordedIdentifierBatchRequest(T0, [lookup]);
        var service = Service();
        foreach (var bad in new[] { valid with { Identifiers = [] }, valid with { RecordedAsOfUtc = default },
            valid with { Identifiers = [lookup with { IdentifierValue = " " }] },
            valid with { Identifiers = [lookup with { IdentifierKind = SecurityIdentifierKind.Unknown }] },
            valid with { Identifiers = [lookup with { IdentifierKind = (SecurityIdentifierKind)123456 }] },
            valid with { Identifiers = [lookup with { IdentifierValue = new string('a', 257) }] },
            valid with { Identifiers = Enumerable.Repeat(lookup, IRecordedIdentifierBatchReader.MaxBatchSize + 1).ToArray() } })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => service.ResolveRecordedIdentifiersAsync(bad));
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ResolveRecordedIdentifiersAsync(valid, new CancellationToken(true)));
        await Assert.ThrowsAsync<NotSupportedException>(() => service.ResolveRecordedIdentifiersAsync(valid));
        _events.ReceivedCalls().Should().BeEmpty();
        _store.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecordedLookup_DivergentPayloadAndEnvelopeCannotSupplyTerms(bool wrongId)
    {
        var envelope = Event(Guid.NewGuid(), 8, T0, "BAD");
        Retain(wrongId ? envelope with { SecurityId = Guid.NewGuid() } : envelope with { StreamVersion = 9 });
        await Assert.ThrowsAsync<InvalidDataException>(() => Service().GetRecordedByIdentifierAsOfAsync(
            SecurityIdentifierKind.Ticker, "BAD", null, T0));
    }

    [Fact]
    public async Task MixedSources_AllowSingleRetainedLookupButCannotSupplyABatch()
    {
        var store = Substitute.For<ISecurityMasterStore, IRecordedSecuritySnapshotSource>();
        var service = new SecurityMasterQueryService(_events, store,
            new SecurityMasterAggregateRebuilder(_events, Substitute.For<ISecurityMasterSnapshotStore>()));
        var id = Guid.NewGuid();
        Retain(Event(id, 3, T0, "ABC"));
        var single = await service.GetRecordedByIdentifierAsOfAsync(SecurityIdentifierKind.Ticker, "ABC", null, T0);
        single!.SecurityId.Should().Be(id);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            service.ResolveRecordedIdentifiersAsync(new(T0, [new(SecurityIdentifierKind.Ticker, "ABC")])));
    }

    private SecurityMasterQueryService Service()
        => new(_events, _store, new SecurityMasterAggregateRebuilder(_events, Substitute.For<ISecurityMasterSnapshotStore>()));

    private void Retain(params SecurityMasterEventEnvelope[] events)
    {
        var retained = events.Select((@event, index) => @event with { GlobalSequence = index + 1 }).ToArray();
        _events.LoadSinceSequenceAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<SecurityMasterEventEnvelope>)retained
                .Where(@event => @event.GlobalSequence > call.ArgAt<long>(0))
                .Take(call.ArgAt<int>(1)).ToArray());
    }

    private static SecurityMasterEventEnvelope Event(Guid id, long version, DateTimeOffset recordedAt,
        string ticker, string displayName = "Retained", string? provider = null, DateTimeOffset? validTo = null)
    {
        var projection = SecurityAssetTermsSchemaRoundTripTests.LegacyProjection("Equity",
            JsonSerializer.SerializeToElement(new { schemaVersion = 1, classification = "Common", shareClass = "A" })) with
        {
            SecurityId = id,
            DisplayName = displayName,
            CommonTerms = JsonSerializer.SerializeToElement(new { displayName, currency = "USD" }),
            PrimaryIdentifierKind = "Ticker",
            PrimaryIdentifierValue = ticker,
            Version = version,
            Identifiers = [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, ticker, true, T0, validTo, provider)]
        };
        return new SecurityMasterEventEnvelope(version, id, version, "TermsAmended", recordedAt, "test", null, null,
            JsonSerializer.SerializeToElement(projection, Meridian.Core.Serialization.SecurityMasterJsonContext.Default.SecurityProjectionRecord),
            JsonSerializer.SerializeToElement(new { }));
    }

    private static SecurityAliasDto Alias(Guid id, string value, DateTimeOffset? validTo = null)
        => new(Guid.NewGuid(), id, "Ticker", value, null, SecurityAliasScope.Operations, null,
            "test", T0, T0, validTo, true);
}
