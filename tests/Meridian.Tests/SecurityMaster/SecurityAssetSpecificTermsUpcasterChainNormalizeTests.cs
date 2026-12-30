using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// <see cref="SecurityAssetSpecificTermsUpcasterChain.Normalize(string)"/> is the asset-specific-terms
/// migrate-on-read entry every reader calls. It stamps v0 payloads, flattens a declared economic-terms
/// v2 document, refuses an untagged payload and preserves unknown future versions.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SecurityAssetSpecificTermsUpcasterChainNormalizeTests
{
    [Fact]
    public void Normalize_UnstampedLegacyPayload_ResolvesToLegacyVersion()
    {
        var json = JsonSerializer.Serialize(new { termsFormat = SecurityTermsFormats.Flat, shareClass = "Common" });

        var result = SecurityAssetSpecificTermsUpcasterChain.Normalize(json);

        result.Should().NotBeNull();
        result!.SchemaVersion.Should().Be(AssetSpecificTermsSchema.Legacy);
    }

    [Fact]
    public void Normalize_EconomicTermsV2Document_FlattensToAcceptedLegacyVersion()
    {
        // A cross-family v2 economic-terms document reaching the asset-specific-terms slot: the chain
        // flattens it to the accepted legacy shape so the promoted version matches what the guard accepts.
        var json = JsonSerializer.Serialize(new
        {
            schemaVersion = EconomicTermsSchema.Current,
            termsFormat = SecurityTermsFormats.Economic,
            maturity = new { maturityDate = "2030-06-30" },
            coupon = new { couponType = "Fixed", couponRate = 5.25m }
        });

        var result = SecurityAssetSpecificTermsUpcasterChain.Normalize(json);

        result.Should().NotBeNull();
        result!.SchemaVersion.Should().Be(AssetSpecificTermsSchema.Legacy);
        result.Payload.TryGetProperty("maturityDate", out _).Should().BeTrue("the v2 maturity block is flattened");
        result.Payload.TryGetProperty("couponType", out _).Should().BeTrue("the v2 coupon block is flattened");
    }

    [Fact]
    public void Normalize_CustomAssetProfilePayload_PreservesItsVersion()
    {
        var json = JsonSerializer.Serialize(new
        {
            schemaVersion = AssetSpecificTermsSchema.CustomAssetProfile,
            termsFormat = SecurityTermsFormats.CustomProfile,
            customProfileId = "co-invest-spv",
            profileVersion = 1
        });

        var result = SecurityAssetSpecificTermsUpcasterChain.Normalize(json);

        result.Should().NotBeNull();
        result!.SchemaVersion.Should().Be(AssetSpecificTermsSchema.CustomAssetProfile);
    }

    [Fact]
    public void Normalize_UntaggedPayload_IsRefusedPrecisely()
    {
        // ADR-024 amendment 2026-11-13 step 5: the chain dispatches on the declared tag alone.
        var upcast = () => SecurityAssetSpecificTermsUpcasterChain.Normalize(JsonSerializer.Serialize(new { schemaVersion = 1, shareClass = "Common" }));

        upcast.Should().Throw<SecurityTermsFormatUndeclaredException>();
    }

    [Fact]
    public void Normalize_InvalidJson_ReturnsNull()
    {
        SecurityAssetSpecificTermsUpcasterChain.Normalize("not json").Should().BeNull();
    }
}
