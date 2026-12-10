using FluentAssertions;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

[Trait("Category", "Unit")]
public sealed class ReviewedResponseReplayTests
{
    private static readonly DateOnly ReviewDate = new(2026, 12, 10);
    private static ReviewedResponseReplay.Approval Approved(params string[] formats) =>
        new("synthetic-provider", "synthetic permission evidence", "synthetic-review", true,
            ReviewDate.AddDays(1), formats, DerivedValuesAllowed: true);

    [Fact]
    public void UnknownRights_UsesSyntheticSubstitute()
    {
        var result = ReviewedResponseReplay.ImportDailyBar("""{"o":100,"h":101,"l":99,"c":100,"v":5,"token":"secret"}""",
            null, """{"synthetic":true}""", ReviewDate);
        result.Origin.Should().Be("synthetic-substitute");
        result.Body.Should().Be("""{"synthetic":true}""");
    }

    [Fact]
    public async Task ApprovedProjection_StripsUnknownFields_AndReplaysWithoutLiveCapture()
    {
        var result = ReviewedResponseReplay.ImportDailyBar(
            """{"o":100,"h":101,"l":99,"c":100,"v":5,"symbol":"private-symbol","token":"secret","account":"private-account"}""",
            Approved(ReviewedResponseReplay.DailyBar), "{}", ReviewDate);
        result.Origin.Should().Be("reviewed-projection");
        result.Body.Should().NotContain("secret").And.NotContain("private-").And.Contain("ZZSYN-REPLAY");
        result.ReviewReference.Should().HaveLength(64);
        result.LicenseEvidenceDigest.Should().HaveLength(64);
        using var sim = new ProviderSimulation(new("reviewed-projection", 1, "provider.example", [new("GET", "/bars", 200, result.Body)]));
        using var client = sim.CreateClient();
        (await client.GetStringAsync("https://provider.example/bars")).Should().Be(result.Body);
        sim.Complete.Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"o":100,"h":90,"l":99,"c":100,"v":5}""")]
    [InlineData("""{"o":100,"h":101,"l":99,"c":100,"v":"secret"}""")]
    [InlineData("""{"unknown":true}""")]
    [InlineData("""{"o":100,"h":101,"l":99,"c":100,"v":5,"c":101}""")]
    public void InvalidReviewedShape_FallsBackWithoutRetainingTheRecording(string body)
    {
        var result = ReviewedResponseReplay.ImportDailyBar(body, Approved(ReviewedResponseReplay.DailyBar), "{}", ReviewDate);
        result.Body.Should().Be("{}");
        result.Origin.Should().Be("synthetic-substitute");
    }

    [Theory]
    [InlineData(ReviewedResponseReplay.OptionQuote, """{"bid":null,"ask":5.1,"strike":100,"multiplier":100,"right":"call","token":"private"}""", "ZZSYN-OPTION")]
    [InlineData(ReviewedResponseReplay.EconomicRate, """{"value":-0.25,"unit":"percent","account":"private"}""", "ZZSYN-RATE")]
    [InlineData(ReviewedResponseReplay.CorporateDividend, """{"amount":0.25,"currency":"USD","cusip":"private"}""", "ZZSYN-DIVIDEND")]
    public void ExplicitlyApprovedShape_ReplacesIdentityAndStripsUnexpectedFields(string format, string body, string identity)
    {
        var result = ReviewedResponseReplay.Import(format, body, Approved(format), "{}", ReviewDate);
        result.Origin.Should().Be("reviewed-projection");
        result.Body.Should().Contain(identity).And.NotContain("private");
        if (format == ReviewedResponseReplay.OptionQuote)
            result.Body.Should().Contain("\"bid\":null");
    }

    [Fact]
    public void ExpiredWrongScopeOrPrivateAccountRecording_CannotBeImported()
    {
        const string body = """{"value":1,"unit":"percent","account":"private"}""";
        var approval = Approved(ReviewedResponseReplay.EconomicRate);
        var expired = ReviewedResponseReplay.Import(ReviewedResponseReplay.EconomicRate, body,
            approval with { ValidThrough = ReviewDate.AddDays(-1) }, "{}", ReviewDate);
        var wrongScope = ReviewedResponseReplay.Import(ReviewedResponseReplay.EconomicRate, body,
            Approved(ReviewedResponseReplay.OptionQuote), "{}", ReviewDate);
        var unapprovedDerivation = ReviewedResponseReplay.Import(ReviewedResponseReplay.EconomicRate, body,
            approval with { DerivedValuesAllowed = false }, "{}", ReviewDate);
        var privateAccount = ReviewedResponseReplay.Import("account-balance", body,
            Approved("account-balance"), "{}", ReviewDate);
        foreach (var result in new[] { expired, wrongScope, unapprovedDerivation, privateAccount })
        {
            result.Origin.Should().Be("synthetic-substitute");
            result.Body.Should().Be("{}");
            result.LicenseEvidenceDigest.Should().BeNull();
        }
    }
}
