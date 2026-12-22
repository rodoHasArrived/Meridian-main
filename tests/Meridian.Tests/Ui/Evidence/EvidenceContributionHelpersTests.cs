using FluentAssertions;
using Meridian.Ui.Shared.Evidence;
using Xunit;

namespace Meridian.Tests.Ui.Evidence;

/// <summary>
/// Pins how a fund-event subject id yields its fund profile. The subject resolver and the
/// private-capital fund-event contributor both scope evidence with this one parser.
/// </summary>
public sealed class EvidenceContributionHelpersTests
{
    [Theory]
    [InlineData("fund-event:alpha:1", "alpha")]
    [InlineData("FUND-EVENT:alpha:1", "alpha")]
    [InlineData(" fund-event : alpha : 1 ", "alpha")]
    [InlineData("fund-event:alpha:call:2026-12", "alpha")]
    [InlineData("fund-event::alpha:1:x", "alpha")]
    public void TryResolveFundProfileIdFromFundEventId_ReadsTheSecondPart(string subjectId, string expected)
    {
        EvidenceContributionHelpers.TryResolveFundProfileIdFromFundEventId(subjectId).Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("fund-event:alpha")]
    [InlineData("fund-event::alpha")]
    [InlineData("payment-intent:alpha:1")]
    [InlineData("alpha")]
    public void TryResolveFundProfileIdFromFundEventId_OtherShapes_ReturnNull(string subjectId)
    {
        EvidenceContributionHelpers.TryResolveFundProfileIdFromFundEventId(subjectId).Should().BeNull();
    }
}
