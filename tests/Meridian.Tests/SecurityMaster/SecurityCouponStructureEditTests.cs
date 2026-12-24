using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Tests.SecurityMaster;

/// <summary>The one edit that changes a bond's coupon type together with the terms the type needs.</summary>
[Trait("Category", "Unit")]
public sealed class SecurityCouponStructureEditTests
{
    [Theory]
    [InlineData("""{"couponType":"Fixed"}""", "couponRate")]
    [InlineData("""{"couponType":"Fixed","couponRate":null}""", "couponRate")]
    [InlineData("""{"couponType":"InflationLinked","couponRate":1.25}""", "inflationIndex")]
    [InlineData("""{"couponType":"Floating","spreadBps":125}""", "floatingIndex")]
    [InlineData("""{"couponType":"Step","stepSchedule":[]}""", "stepSchedule")]
    [InlineData("""{"couponType":"ZeroCoupon","couponRate":0}""", "does not use 'couponRate'")]
    [InlineData("""{"couponType":"Fixed","couponRate":4.25,"spreadBps":10}""", "does not use 'spreadBps'")]
    [InlineData("""{"couponType":"Fixed","couponRate":"4.25"}""", "JSON number")]
    [InlineData("""{"couponType":"Fixed","couponRate":4.25,"dayCount":"weekly"}""", "dayCount")]
    [InlineData("""{"couponType":"Fixed","couponRate":4.25,"maturity":"2034-05-15"}""", "'maturity' is not a coupon term")]
    [InlineData("""{"couponType":"Floter","couponRate":4.25}""", "Floter")]
    [InlineData("""{"couponRate":4.25}""", "couponType")]
    [InlineData("Fixed", "JSON object")]
    public void AnIncompleteOrContradictoryCoupon_IsRefusedByName(string value, string expected)
    {
        Validate("Bond", value, out var error).Should().BeFalse();
        error.Should().Contain(expected);
    }

    [Theory]
    [InlineData("""{"couponType":"Fixed","couponRate":0}""")]
    [InlineData("""{"couponType":"ZeroCoupon"}""")]
    [InlineData("""{"couponType":"Floating","floatingIndex":"SOFR","spreadBps":125,"dayCount":"ACT/360"}""")]
    [InlineData("""{"couponType":"Step","stepSchedule":[{"effectiveDate":"2024-05-15","rate":4}]}""")]
    public void ACompleteCoupon_IsAccepted_ForBondsOnly(string value)
    {
        Validate("Bond", value, out var error).Should().BeTrue(error);
        Validate("Equity", value, out _).Should().BeFalse();
    }

    [Fact]
    public void ATypeChange_ClearsTheOldCoupon_AndKeepsTheDayCountOnlyWhereItIsUsed()
    {
        const string floating = """{"par":1000,"couponType":"Floating","couponRate":null,"floatingIndex":"SOFR","spreadBps":125,"stepSchedule":[],"dayCountConvention":"ACT/360"}""";

        Apply(floating, """{"couponType":"Fixed","couponRate":4.25}""")
            .Should().Be("""{"par":1000,"couponType":"Fixed","couponRate":4.25,"floatingIndex":null,"spreadBps":null,"stepSchedule":[],"dayCountConvention":"ACT/360"}""");
        Apply(floating, """{"couponType":"ZeroCoupon"}""")
            .Should().Be("""{"par":1000,"couponType":"ZeroCoupon","couponRate":null,"floatingIndex":null,"spreadBps":null,"stepSchedule":[],"dayCount":null}""");
        Apply("""{"couponType":"Fixed","couponRate":4.25}""", """{"couponType":"InflationLinked","couponRate":1.25,"inflationIndex":"CPURNSA"}""")
            .Should().Be("""{"couponType":"InflationLinked","couponRate":1.25,"inflationIndex":"CPURNSA"}""");
    }

    [Fact]
    public void WhileTheTypeStays_ATermTheEditLeavesOutIsKept_AndANullClearsIt()
    {
        const string floating = """{"couponType":"Floating","floatingIndex":"SOFR","spreadBps":125,"capRate":7}""";

        Apply(floating, """{"couponType":"Floating","floatingIndex":"SONIA","capRate":null}""")
            .Should().Be("""{"couponType":"Floating","floatingIndex":"SONIA","spreadBps":125,"capRate":null}""");
    }

    private static bool Validate(string assetClass, string value, out string? error)
        => SecurityAssetTermsFieldEditValidator.TryValidate(assetClass, "assetSpecificTerms.couponStructure", value, out _, out error);

    // Rewritten keys move to the end of the object, so compare them in a fixed order.
    private static string Apply(string terms, string value)
    {
        var document = JsonNode.Parse(terms)!.AsObject();
        SecurityCouponStructureEdit.Apply(document, "Bond", value);
        string[] order = ["par", "couponType", "couponRate", "inflationIndex", "floatingIndex", "spreadBps", "capRate", "stepSchedule", "dayCount", "dayCountConvention"];
        document.Select(static property => property.Key).Should().BeSubsetOf(order);
        return new JsonObject(order.Where(document.ContainsKey)
            .Select(key => KeyValuePair.Create(key, document[key]?.DeepClone()))).ToJsonString();
    }
}
