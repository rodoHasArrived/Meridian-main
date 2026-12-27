using FluentAssertions;
using Meridian.Application.Integrations;
using Xunit;

namespace Meridian.Tests.Application.Integrations;

/// <summary>
/// Pins the bound that the monitoring, staging-review, quarantine-review and identity-preview
/// reads all apply to a requested recent-run count.
/// </summary>
public sealed class ProviderIntegrationRecentRunLimitTests
{
    [Theory]
    [InlineData(int.MinValue, 10)]
    [InlineData(-1, 10)]
    [InlineData(0, 10)]
    [InlineData(1, 1)]
    [InlineData(10, 10)]
    [InlineData(50, 50)]
    [InlineData(51, 50)]
    [InlineData(int.MaxValue, 50)]
    public void Normalize_DefaultsNonPositiveAndCapsAtMax(int requested, int expected)
    {
        ProviderIntegrationRecentRunLimit.Normalize(requested).Should().Be(expected);
    }

    [Fact]
    public void DefaultAndMax_AreThePublishedBounds()
    {
        ProviderIntegrationRecentRunLimit.Default.Should().Be(10);
        ProviderIntegrationRecentRunLimit.Max.Should().Be(50);
    }
}
