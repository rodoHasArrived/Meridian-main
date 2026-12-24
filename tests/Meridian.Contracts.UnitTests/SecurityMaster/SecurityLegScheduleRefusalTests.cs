using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests.SecurityMaster;

/// <summary>
/// Guards the swap-leg read boundary. The failure mode under guard: a retained leg, amortization
/// step or reset fixing that cannot be read is dropped, and the swap then projects cash from the
/// rows that happened to survive.
/// </summary>
public sealed class SecurityLegScheduleRefusalTests
{
    [Theory]
    [InlineData("""{"legs":{}}""", "SM_SCHEDULE_CONTAINER_INVALID", "legs")]
    [InlineData("""{"legs":"broken","swapLegs":[{"legId":"fallback"}]}""", "SM_SCHEDULE_CONTAINER_INVALID", "legs")]
    [InlineData("""{"legs":[null,{"legId":"kept"}]}""", "SM_SCHEDULE_ROW_INVALID", "legs[0]")]
    [InlineData("""{"legs":[{"legId":"kept"},7]}""", "SM_SCHEDULE_ROW_INVALID", "legs[1]")]
    [InlineData("""{"legs":[{"notionalSchedule":{}}]}""", "SM_SCHEDULE_CONTAINER_INVALID", "legs[0].notionalSchedule")]
    [InlineData("""{"legs":[{"notionalSchedule":[1]}]}""", "SM_SCHEDULE_ROW_INVALID", "legs[0].notionalSchedule[0]")]
    [InlineData("""{"legs":[{"notionalSchedule":[{"notional":5}]}]}""", "SM_SCHEDULE_DATE_REQUIRED", "legs[0].notionalSchedule[0].effectiveDate")]
    [InlineData("""{"legs":[{"notionalSchedule":[{"date":"soon","notional":5}]}]}""", "SM_SCHEDULE_DATE_INVALID", "legs[0].notionalSchedule[0].date")]
    [InlineData("""{"legs":[{"notionalSchedule":[{"effectiveDate":"2027-01-01"}]}]}""", "SM_SCHEDULE_VALUE_REQUIRED", "legs[0].notionalSchedule[0].notional")]
    [InlineData("""{"legs":[{"amortizationSchedule":[{"effectiveDate":"2027-01-01","amount":"5 USD"}]}]}""", "SM_SCHEDULE_VALUE_INVALID", "legs[0].amortizationSchedule[0].amount")]
    [InlineData("""{"legs":[{"notionalSchedule":[{"effectiveDate":"2027-01-01","notional":0}]}]}""", "SM_SCHEDULE_RANGE_INVALID", "legs[0].notionalSchedule[0].notional")]
    [InlineData("""{"legs":[{"notionalSchedule":[{"effectiveDate":"2027-01-01","notional":9},{"effectiveDate":"2027-01-01","notional":8}]}]}""", "SM_SCHEDULE_DUPLICATE_DATE", "legs[0].notionalSchedule[1].effectiveDate")]
    [InlineData("""{"legs":[{"resetSchedule":[{"fixingRate":0.03}]}]}""", "SM_SCHEDULE_DATE_REQUIRED", "legs[0].resetSchedule[0].resetDate")]
    [InlineData("""{"legs":[{"fixings":[{"resetDate":"2026-04-15","fixingRate":"unknown"}]}]}""", "SM_SCHEDULE_VALUE_INVALID", "legs[0].fixings[0].fixingRate")]
    [InlineData("""{"legs":[{"resetSchedule":[{"resetDate":"2026-04-15"},{"fixingDate":"2026-04-15"}]}]}""", "SM_SCHEDULE_DUPLICATE_DATE", "legs[0].resetSchedule[1].fixingDate")]
    [InlineData("""{"legs":[{"notional":"5 USD","faceAmount":9}]}""", "SM_SCHEDULE_VALUE_INVALID", "legs[0].notional")]
    [InlineData("""{"legs":[{"notional":0}]}""", "SM_SCHEDULE_RANGE_INVALID", "legs[0].notional")]
    [InlineData("""{"legs":[{"fixedRate":"abc","rate":0.03}]}""", "SM_SCHEDULE_VALUE_INVALID", "legs[0].fixedRate")]
    [InlineData("""{"legs":[{"exchangesPrincipal":"maybe"}]}""", "SM_SCHEDULE_VALUE_INVALID", "legs[0].exchangesPrincipal")]
    [InlineData("""{"effectiveDate":"2026-01-01","maturityDate":"2030-01-01","legs":[{"notionalSchedule":[{"effectiveDate":"2040-01-01","notional":9}]}]}""", "SM_SCHEDULE_RANGE_INVALID", "legs[0].notionalSchedule[0]")]
    public void MalformedLegEconomics_AreRefusedWithTheSourcePath(string terms, string code, string path)
    {
        Action resolve = () => StructuredCashFlowTermsResolver.Resolve(Security("Swap", terms));

        var diagnostic = resolve.Should().Throw<SecurityScheduleValidationException>()
            .Which.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Code.Should().Be(code);
        diagnostic.Path.Should().Be(path);
    }

    [Fact]
    public void EveryMalformedRow_IsReportedInOneRefusal()
    {
        Action resolve = () => StructuredCashFlowTermsResolver.Resolve(Security("Swap",
            """{"legs":[{"notionalSchedule":[1]},{"resetSchedule":[{"resetDate":"x"}]}]}"""));

        resolve.Should().Throw<SecurityScheduleValidationException>().Which.Diagnostics
            .Select(static item => item.Path).Should().Equal("legs[0].notionalSchedule[0]", "legs[1].resetSchedule[0].resetDate");
    }

    [Theory]
    [InlineData("""{"resetSchedule":"broken"}""", "SM_SCHEDULE_CONTAINER_INVALID", "resetSchedule")]
    [InlineData("""{"resetSchedule":[4]}""", "SM_SCHEDULE_ROW_INVALID", "resetSchedule[0]")]
    [InlineData("""{"resetSchedule":[{"fixingRate":4}]}""", "SM_SCHEDULE_DATE_REQUIRED", "resetSchedule[0].resetDate")]
    public void MalformedFloatingBondFixings_AreRefused(string fields, string code, string path)
    {
        var terms = """{"couponType":"Floating","floatingIndex":"SOFR",""" + fields[1..];
        Action resolve = () => StructuredCashFlowTermsResolver.Resolve(Security("Bond", terms));

        var diagnostic = resolve.Should().Throw<SecurityScheduleValidationException>()
            .Which.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Code.Should().Be(code);
        diagnostic.Path.Should().Be(path);
    }

    [Fact]
    public void TextInAnotherClassesLegsField_IsNotALegSchedule()
        => StructuredCashFlowTermsResolver.Resolve(Security("CustomAsset", """{"profileFields":{"legs":"three-leg package"}}"""))
            .Legs.Should().BeNull();

    [Fact]
    public void RecordTerms_StayReadable_SoAMalformedLegCanBeRepaired()
    {
        var security = Security("Swap", """{"maturityDate":"2030-01-01","legs":[7]}""");

        StructuredCashFlowTermsResolver.ResolveRecordTerms(security).Should().BeEquivalentTo(
            new { MaturityDate = new DateOnly(2030, 1, 1), Legs = (IReadOnlyList<StructuredCashFlowLeg>?)null });
        FluentActions.Invoking(() => StructuredCashFlowTermsResolver.Resolve(security))
            .Should().Throw<SecurityScheduleValidationException>();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"legs":null}""")]
    [InlineData("""{"legs":[]}""")]
    public void AbsentOrEmptyLegs_StayAbsent(string terms)
        => StructuredCashFlowTermsResolver.Resolve(Security("Swap", terms)).Legs.Should().BeNull();

    [Fact]
    public void ValidLegacySpellings_AndUnobservedFixings_AreUnchanged()
    {
        var leg = StructuredCashFlowTermsResolver.Resolve(Security("Swap",
            """
            {"legs":[],"swapLegs":[{"legId":"float","index":"SOFR",
              "amortizationSchedule":[{"date":"2027-01-01","amount":"900"},{"date":"2026-07-01","amount":950}],
              "fixings":[{"fixingDate":"2026-04-15","fixing":0.03},{"resetDate":"2026-07-15","fixingRate":null}]}]}
            """)).Legs.Should().ContainSingle().Which;

        leg.NotionalSchedule.Should().Equal(
            new StructuredCashFlowNotionalStep(new DateOnly(2027, 1, 1), 900m),
            new StructuredCashFlowNotionalStep(new DateOnly(2026, 7, 1), 950m));
        leg.ResetSchedule.Should().Equal(
            new StructuredCashFlowResetFixing(new DateOnly(2026, 4, 15), 0.03m),
            new StructuredCashFlowResetFixing(new DateOnly(2026, 7, 15), null));
    }

    private static SecurityDetailDto Security(string assetClass, string terms) => new(
        Guid.Parse("7a3f7a52-3b0e-4a51-9f0a-6f7e2b1c9d10"), assetClass, SecurityStatusDto.Active, "Leg schedule fixture", "USD",
        Json("""{"currency":"USD"}"""), Json(terms), [], [], 1, DateTimeOffset.UnixEpoch, null);

    private static JsonElement Json(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }
}
