using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Storage.SecurityMaster;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using static Meridian.Tests.SecurityMaster.ValidTime.ValidTimeTestData;

namespace Meridian.Tests.SecurityMaster.ValidTime;

/// <summary>
/// Every event stores the whole state it was recorded with, so an identifier change also stores a coupon.
/// It must not count as a term assertion: that ended corrections early and carried newer coupons back.
/// </summary>
public sealed class IdentityEventValidTimeTests
{
    private static readonly Guid SecurityId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly SecurityIdentifierDto NewCusip =
        new(SecurityIdentifierKind.Cusip, "000000AA0", false, Utc(2026, 6, 1));

    [Fact]
    public async Task IdentifierChange_DoesNotEndACorrectionRecordedLater()
    {
        var original = Definition(SecurityId, 5m);
        var query = Query(
            Event(1, original, Utc(2025, 1, 1)),
            Event(2, original with { Identifiers = [NewCusip] }, Utc(2026, 6, 1)),
            Event(3, Definition(SecurityId, 5.5m) with { Identifiers = [NewCusip] }, Utc(2026, 3, 1), recordedAt: Utc(2026, 8, 1)));

        (await CouponAt(query, Utc(2026, 5, 1))).Should().Be(5.5m);
        (await CouponAt(query, Utc(2026, 7, 1))).Should().Be(5.5m, "the CUSIP change in June asserts no coupon");
        var timeline = await query.GetTimelineAsync(SecurityId);
        timeline.Select(static segment => segment.StreamVersion).Should().Equal(1, 3);
        timeline[^1].ValidTo.Should().BeNull();
    }

    [Fact]
    public async Task LateIdentifierChange_DoesNotCarryANewerCouponBackToItsDate()
    {
        var repriced = Definition(SecurityId, 6m);
        var query = Query(
            Event(1, Definition(SecurityId, 5m), Utc(2025, 1, 1)),
            Event(2, repriced, Utc(2026, 7, 1)),
            Event(3, repriced with { Identifiers = [NewCusip] }, Utc(2026, 3, 1), recordedAt: Utc(2026, 8, 1)));

        (await CouponAt(query, Utc(2026, 5, 1))).Should().Be(5m, "6% applies from July, whenever the CUSIP was entered");
        (await CouponAt(query, Utc(2026, 7, 1))).Should().Be(6m);
    }

    [Fact]
    public async Task IdentifierChange_StaysReadableOnThePeriodItAppliesTo()
    {
        var original = Definition(SecurityId, 5m);
        var query = Query(
            Event(1, original, Utc(2025, 1, 1)),
            Event(2, original with { Identifiers = [NewCusip] }, Utc(2026, 6, 1)));

        (await query.GetAsync(SecurityId, Utc(2026, 5, 31)))!.Definition.Identifiers.Should().BeEmpty();
        (await query.GetAsync(SecurityId, Utc(2026, 6, 1)))!.Definition.Identifiers.Should().Equal(NewCusip);
        var segment = (await query.GetTimelineAsync(SecurityId)).Should().ContainSingle().Which;
        segment.Definition.Identifiers.Should().Equal(NewCusip);
        segment.StreamVersion.Should().Be(1);
        segment.RecordedStreamVersion.Should().Be(2, "version 2 still carries version 1's terms");
    }

    [Fact]
    public async Task EventChangingIdentifiersAndTerms_StillAssertsTerms()
    {
        var query = Query(
            Event(1, Definition(SecurityId, 5m), Utc(2025, 1, 1)),
            Event(2, Definition(SecurityId, 6m) with { Identifiers = [NewCusip] }, Utc(2026, 6, 1)));

        (await CouponAt(query, Utc(2026, 6, 1))).Should().Be(6m);
    }

    [Fact]
    public async Task RestatedCoupon_WithNothingElseChanged_AppliesFromItsEarlierDate()
    {
        var repriced = Definition(SecurityId, 6m);
        var query = Query(
            Event(1, Definition(SecurityId, 5m), Utc(2025, 1, 1)),
            Event(2, repriced, Utc(2026, 7, 1)),
            Event(3, repriced, Utc(2026, 4, 1), recordedAt: Utc(2026, 8, 1)));

        (await CouponAt(query, Utc(2026, 5, 1))).Should().Be(6m, "a restatement repeats the recorded coupon on purpose");
        (await CouponAt(query, Utc(2026, 3, 1))).Should().Be(5m);
    }

    [Fact]
    public async Task Deactivation_EndsThePeriodButKeepsTheTermsThatGovernItsDate()
    {
        var corrected = Definition(SecurityId, 5.5m);
        var query = Query(
            Event(1, Definition(SecurityId, 5m), Utc(2025, 1, 1)),
            Event(2, Definition(SecurityId, 6m), Utc(2026, 7, 1)),
            Event(3, corrected, Utc(2026, 3, 1), recordedAt: Utc(2026, 8, 1)),
            Event(4, corrected with { Status = SecurityStatusDto.Inactive, EffectiveTo = Utc(2026, 12, 1) }, Utc(2026, 12, 1)));

        var closed = (await query.GetAsync(SecurityId, Utc(2026, 12, 15)))!.Definition;
        closed.Status.Should().Be(SecurityStatusDto.Inactive);
        Coupon(closed).Should().Be(6m, "the deactivation was recorded beside the March correction but does not reassert it");
        (await query.GetAsync(SecurityId, Utc(2026, 11, 30)))!.Definition.Status.Should().Be(SecurityStatusDto.Active);
    }

    [Fact]
    public async Task CorrectionBehindACallScheduleChange_IsBoundedByIt()
    {
        var withCalls = Definition(SecurityId, 5m) with
        {
            EconomicTerms = Json("""{"couponRate":5,"call":{"callDate":"2028-01-01"}}""")
        };
        var query = Query(
            Event(1, Definition(SecurityId, 5m), Utc(2025, 1, 1)),
            Event(2, withCalls, Utc(2026, 7, 1)),
            Event(3, withCalls with { EconomicTerms = Json("""{"couponRate":5.5,"call":{"callDate":"2028-01-01"}}""") },
                Utc(2026, 3, 1), recordedAt: Utc(2026, 8, 1)));

        (await query.GetTimelineAsync(SecurityId)).Single(static segment => segment.StreamVersion == 3)
            .ValidTo.Should().Be(Utc(2026, 7, 1), "a genuine later term change still bounds the correction");
    }

    [Fact]
    public void Rename_IsNotATermChange()
        => SecurityTermsValidTime.Classify(Definition(SecurityId, 5m), Definition(SecurityId, 5m, displayName: "Renamed Note"))
            .Should().Be(SecurityTermsEventKind.IdentityOnly);

    [Fact]
    public void ChangeHistory_ShowsNoPeriodForAnIdentifierChange()
    {
        var original = Definition(SecurityId, 5m);
        var history = SecurityMasterWorkbenchQueryService.BuildChangeHistory(
        [
            Event(1, original, Utc(2025, 1, 1)),
            Event(2, original with { Identifiers = [NewCusip] }, Utc(2026, 6, 1))
        ]).ToDictionary(static item => item.StreamVersion);

        history[1].ValidToUtc.Should().BeNull();
        history[1].AssertsTerms.Should().BeTrue();
        history[2].AssertsTerms.Should().BeFalse();
        history[2].ValidFromUtc.Should().BeNull();
    }

    [Fact]
    public async Task History_KeepsTheNewestEventsWhenBounded()
    {
        var events = Substitute.For<ISecurityMasterEventStore>();
        events.LoadAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(
            Enumerable.Range(1, 5).Select(version => Event(version, Definition(SecurityId, version), Utc(2025, version, 1))).ToArray());
        var service = new SecurityMasterQueryService(events, Substitute.For<ISecurityMasterStore>(),
            new SecurityMasterAggregateRebuilder(events, Substitute.For<ISecurityMasterSnapshotStore>()));

        (await service.GetHistoryAsync(new SecurityHistoryRequest(SecurityId, 2)))
            .Select(static item => item.StreamVersion).Should().Equal(5, 4);
    }

    private static async Task<decimal> CouponAt(SecurityMasterValidTimeQuery query, DateTimeOffset at)
        => Coupon((await query.GetAsync(SecurityId, at))!.Definition);

    private static decimal Coupon(SecurityEconomicDefinitionRecord definition)
        => definition.EconomicTerms.GetProperty("couponRate").GetDecimal();

    private static SecurityMasterValidTimeQuery Query(params SecurityMasterEventEnvelope[] stream)
    {
        var events = Substitute.For<ISecurityMasterEventStore>();
        events.LoadAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(stream);
        return new SecurityMasterValidTimeQuery(events);
    }

    private static SecurityMasterEventEnvelope Event(
        long version, SecurityEconomicDefinitionRecord definition, DateTimeOffset validFrom, DateTimeOffset? recordedAt = null)
        => new(
            GlobalSequence: version,
            SecurityId: SecurityId,
            StreamVersion: version,
            EventType: version == 1 ? "SecurityCreated" : "TermsAmended",
            EventTimestamp: recordedAt ?? validFrom,
            Actor: "test",
            CorrelationId: null,
            CausationId: null,
            Payload: JsonSerializer.SerializeToElement(
                definition with { Version = version }, SecurityMasterJsonContext.Default.SecurityEconomicDefinitionRecord),
            Metadata: Json($$"""{"sourceSystem":"test","validFrom":"{{validFrom.UtcDateTime:O}}"}"""),
            PayloadType: SecurityMasterEventPayloads.EconomicDefinition,
            PayloadVersion: SecurityMasterEventPayloads.EconomicDefinitionVersion);
}
