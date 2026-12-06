using FluentAssertions;
using Meridian.Strategies.Promotions;

namespace Meridian.Tests.Strategies;

/// <summary>
/// The promotion gate and the operator readiness view both read evidence references through
/// <see cref="PromotionEvidenceReference"/>. Expected values are stated literally.
/// </summary>
public sealed class PromotionEvidenceReferenceTests
{
    [Theory]
    [InlineData("RISK_CONTROLS_REVIEWED:evidence/risk-1", "RISK_CONTROLS_REVIEWED")]
    [InlineData("  risk-controls reviewed : evidence/risk-1", "RISK_CONTROLS_REVIEWED")]
    [InlineData("risk_controls_reviewed", "RISK_CONTROLS_REVIEWED")]
    [InlineData("LIVE_OVERRIDE_REVIEWED:https://vault/x?id=OVR-1", "LIVE_OVERRIDE_REVIEWED")]
    [InlineData(":evidence-without-an-item", "")]
    [InlineData("   ", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void GetRequirementKey_ReturnsTheNormalizedItemBeforeTheFirstColon(string? reference, string expected)
        => PromotionEvidenceReference.GetRequirementKey(reference).Should().Be(expected);

    [Theory]
    [InlineData("RISK_CONTROLS_REVIEWED:evidence/risk-1", "evidence/risk-1")]
    [InlineData("RISK_CONTROLS_REVIEWED:  evidence/risk-1  ", "evidence/risk-1")]
    // Only the first colon separates item from evidence, so a URL survives intact.
    [InlineData("LIVE_OVERRIDE_REVIEWED:https://vault/x?id=OVR-1", "https://vault/x?id=OVR-1")]
    [InlineData("RISK_CONTROLS_REVIEWED:", "")]
    [InlineData("RISK_CONTROLS_REVIEWED:   ", "")]
    [InlineData("RISK_CONTROLS_REVIEWED", "")]
    [InlineData("   ", "")]
    [InlineData(null, "")]
    public void GetValue_ReturnsTheTrimmedEvidenceAfterTheFirstColon(string? reference, string expected)
        => PromotionEvidenceReference.GetValue(reference).Should().Be(expected);

    [Theory]
    [InlineData("OVR-1", "OVR-1", true)]
    [InlineData("ovr-1", "OVR-1", true)]
    [InlineData("https://vault/overrides/OVR-1", "OVR-1", true)]
    [InlineData("https://vault/x?id=OVR-1&v=2", "OVR-1", true)]
    [InlineData("evidence-a, OVR-1; evidence-b", "OVR-1", true)]
    // A different override whose id merely starts with, or contains, the active one must not pass.
    [InlineData("https://vault/overrides/OVR-12", "OVR-1", false)]
    [InlineData("https://vault/overrides/XOVR-1", "OVR-1", false)]
    [InlineData("OVR-1-superseded", "OVR-1", false)]
    [InlineData("", "OVR-1", false)]
    public void ContainsToken_MatchesWholeSegmentsOnly(string value, string token, bool expected)
        => PromotionEvidenceReference.ContainsToken(value, token).Should().Be(expected);

    [Fact]
    public void RequirementKey_UsesTheSameSpellingAsTheApprovalChecklist()
    {
        // A reference filed under a required item, however it is typed, must be found by that item.
        foreach (var required in PromotionApprovalChecklist.CreateRequiredFor(Meridian.Strategies.Models.RunType.Live))
        {
            var typed = required.ToLowerInvariant().Replace('_', '-');
            PromotionEvidenceReference.GetRequirementKey($" {typed} : evidence/1").Should().Be(required);
            PromotionApprovalChecklist.Normalize([typed]).Should().Equal(required);
        }
    }
}
