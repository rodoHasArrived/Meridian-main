using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// The retired preferred <c>dividendType</c> mixed how the rate is set with whether dividends
/// accumulate. These tests pin the split: legacy values fill only the dimension they name, a
/// fixed-rate cumulative preferred is representable, and contradictions are refused.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PreferredDividendDimensionsTests
{
    [Theory]
    [InlineData("Fixed", "Fixed", null)]
    [InlineData("Floating", "Floating", null)]
    [InlineData("Cumulative", null, "Cumulative")]
    public void LegacyValue_FillsOnlyTheDimensionItNames(string legacy, string? calculation, string? accumulation)
    {
        var resolved = PreferredDividendDimensions.Resolve(legacy, null, null);

        resolved.Calculation.Should().Be(calculation);
        resolved.Accumulation.Should().Be(accumulation);
    }

    [Fact]
    public void ExplicitDimensions_CombineWithANonConflictingLegacyValue()
    {
        var resolved = PreferredDividendDimensions.Resolve("Cumulative", "Fixed", null);

        resolved.Should().Be(new PreferredDividendDimensions("Fixed", "Cumulative"));
        resolved.IsCumulative.Should().BeTrue();
        resolved.LegacyLabel.Should().Be("Cumulative");
    }

    [Theory]
    [InlineData("Fixed", "Floating", null)]
    [InlineData("Floating", "Fixed", null)]
    [InlineData("Cumulative", null, "NonCumulative")]
    public void LegacyValue_ThatContradictsAnExplicitDimension_IsRefused(string legacy, string? calculation, string? accumulation)
    {
        PreferredDividendDimensions.TryResolve(legacy, calculation, accumulation, out _, out var error).Should().BeFalse();
        error.Should().Contain("contradicts");
    }

    [Theory]
    [InlineData("Participating", null, null)]
    [InlineData(null, "Cumulative", null)]
    [InlineData(null, null, "Fixed")]
    public void ValuesOutsideTheirVocabulary_AreRefused(string? legacy, string? calculation, string? accumulation)
        => PreferredDividendDimensions.TryResolve(legacy, calculation, accumulation, out _, out _).Should().BeFalse();

    [Fact]
    public void UnknownAccumulation_LeavesIsCumulativeUnknown()
    {
        var resolved = PreferredDividendDimensions.Resolve("Fixed", null, null);

        resolved.IsCumulative.Should().BeNull("a legacy Fixed record never said whether dividends accumulate");
        new PreferredDividendDimensions(null, "NonCumulative").IsCumulative.Should().BeFalse();
    }

    [Fact]
    public void LegacyCumulativeRecord_RoundTripsThroughTheDomainWithoutGuessingTheRate()
    {
        var payload = PreferredEquity(preferred => preferred["dividendType"] = "Cumulative");

        var written = SecurityAssetTermsSchemaRoundTripTests.SerializeThroughDomain("Equity", payload);
        var preferred = written.GetProperty("preferredTerms");

        preferred.TryGetProperty("dividendType", out _).Should().BeFalse();
        preferred.GetProperty("dividendCalculation").ValueKind.Should().Be(JsonValueKind.Null);
        preferred.GetProperty("dividendAccumulation").GetString().Should().Be("Cumulative");

        SecurityAssetTermsSchemaRoundTripTests.SerializeThroughDomain("Equity", written)
            .GetRawText().Should().Be(written.GetRawText(), "the split shape is a fixed point of the codec");
    }

    [Fact]
    public void FixedRateCumulativePreferred_IsRepresentable()
    {
        var payload = PreferredEquity(preferred =>
        {
            preferred["dividendCalculation"] = "Fixed";
            preferred["dividendAccumulation"] = "Cumulative";
        });

        var preferred = SecurityAssetTermsSchemaRoundTripTests.SerializeThroughDomain("Equity", payload).GetProperty("preferredTerms");

        preferred.GetProperty("dividendCalculation").GetString().Should().Be("Fixed");
        preferred.GetProperty("dividendAccumulation").GetString().Should().Be("Cumulative");
    }

    [Fact]
    public void ContradictoryPreferredBlock_IsRefusedByTheCodec()
    {
        var payload = PreferredEquity(preferred =>
        {
            preferred["dividendType"] = "Floating";
            preferred["dividendCalculation"] = "Fixed";
        });

        var act = () => SecurityAssetTermsSchemaRoundTripTests.SerializeThroughDomain("Equity", payload);

        act.Should().Throw<Exception>().Where(ex => ex.ToString().Contains("contradicts"));
    }

    [Fact]
    public void PreferredBlock_WithNoDividendDimension_IsRefusedByTheCodec()
    {
        var payload = PreferredEquity(_ => { });

        var act = () => SecurityAssetTermsSchemaRoundTripTests.SerializeThroughDomain("Equity", payload);

        act.Should().Throw<Exception>().Where(ex => ex.ToString().Contains("dividendAccumulation"));
    }

    private static JsonObject PreferredEquity(Action<JsonObject> setDividend)
    {
        var preferred = new JsonObject
        {
            ["dividendRate"] = 0.05m,
            ["redemptionPrice"] = 25m,
            ["liquidationPreference"] = new JsonObject { ["kind"] = "Pari" }
        };
        setDividend(preferred);
        return new JsonObject
        {
            ["classification"] = "Preferred",
            ["preferredTerms"] = preferred
        };
    }
}
