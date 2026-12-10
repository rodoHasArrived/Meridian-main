using FluentAssertions;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

[Trait("Category", "Unit")]
public sealed class ReviewedResponseReplayTests
{
    [Fact]
    public void UnknownRights_UsesSyntheticSubstitute()
    {
        var result = ReviewedResponseReplay.ImportDailyBar("""{"o":100,"h":101,"l":99,"c":100,"v":5,"token":"secret"}""",
            null, """{"synthetic":true}""");
        result.Origin.Should().Be("synthetic-substitute");
        result.Body.Should().Be("""{"synthetic":true}""");
    }

    [Fact]
    public async Task ApprovedProjection_StripsUnknownFields_AndReplaysWithoutLiveCapture()
    {
        var result = ReviewedResponseReplay.ImportDailyBar(
            """{"o":100,"h":101,"l":99,"c":100,"v":5,"symbol":"private-symbol","token":"secret","account":"private-account"}""",
            new("synthetic-provider", "synthetic permission", "synthetic-review", true), "{}");
        result.Origin.Should().Be("reviewed-projection");
        result.Body.Should().NotContain("secret").And.NotContain("private-").And.Contain("ZZSYN-REPLAY");
        using var sim = new ProviderSimulation(new("reviewed-projection", 1, "provider.example", [new("GET", "/bars", 200, result.Body)]));
        using var client = sim.CreateClient();
        (await client.GetStringAsync("https://provider.example/bars")).Should().Be(result.Body);
        sim.Complete.Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"o":100,"h":90,"l":99,"c":100,"v":5}""")]
    [InlineData("""{"o":100,"h":101,"l":99,"c":100,"v":"secret"}""")]
    [InlineData("""{"unknown":true}""")]
    public void InvalidReviewedShape_FallsBackWithoutRetainingTheRecording(string body)
    {
        var result = ReviewedResponseReplay.ImportDailyBar(body,
            new("synthetic-provider", "synthetic permission", "synthetic-review", true), "{}");
        result.Body.Should().Be("{}");
        result.Origin.Should().Be("synthetic-substitute");
    }
}
