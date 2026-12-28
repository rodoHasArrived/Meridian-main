using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class BrokerOrderTermsTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(30);
    private static readonly WorkstationBrokerageAccountLinkDto Link =
        new(Guid.NewGuid(), "sample", "account", "Sample", Now.AddHours(-2), ConnectionId: "login")
        { LinkId = Guid.NewGuid(), Environment = "paper" };
    private static readonly BrokerReportedAccountStateDto State = new(Link.FundAccountId, "sample", "account", "login",
        Now, Now, "active", "RegulationT", false, false, false, true, 3, 2, [], "USD", 0m, 10m, 0m, null, null, null,
        true, [])
    { LinkId = Link.LinkId, Environment = "paper" };
    private static readonly ProviderConnectionCapabilityReportDto Report = new("login", "Sample", "sample",
        "Brokerage", "Trading", true, true, "account", null,
        [new("OrderExecution", "DeclaredByAdapter", "Configured", "Configured", true, true, 1, 1, "Explicit", true, true, false)], []);

    [Theory]
    [InlineData("open-option", "Terms consistent")]
    [InlineData("close-option", "Terms consistent")]
    [InlineData("spread", "Blocked")]
    [InlineData("short", "Terms consistent")]
    [InlineData("equity", "Terms consistent")]
    public void TermsRespectTheLowerReportedLevelAndOnlyDescribeEvidence(string intent, string expected)
    {
        var result = BrokerOrderTerms.Describe(intent, Link, State, Report, Now, MaxAge);
        result.State.Should().Be(expected);
        result.ReportedAt.Should().Be(Now);
        result.Configured.Should().Be("Configured");
    }

    [Fact]
    public void GapsAndStaleDataCannotGiveACleanComparison()
    {
        foreach (var evidence in new[]
        {
            State with { TradingBlocked = null }, State with { AccountBlocked = null }, State with { OptionsApprovedLevel = null },
            State with { ReportedAt = Now - MaxAge - TimeSpan.FromMinutes(1) }, State with { ReportedAt = Now.AddMinutes(1) },
            State with { Environment = "live" }, State with { LinkId = Guid.NewGuid() }, State with { ExternalAccountId = "ACCOUNT" },
            State with { IsComplete = false }, State with { Restrictions = ["Restricted"] }
        })
            BrokerOrderTerms.Describe("open-option", Link, evidence, Report, Now, MaxAge).State.Should().Be("Evidence missing");

        BrokerOrderTerms.Describe("short", Link, State with { MarginRegime = "Other" }, Report, Now, MaxAge)
            .State.Should().Be("Evidence missing");
        BrokerOrderTerms.Describe("short", Link, State with { ShortingEnabled = false }, Report, Now, MaxAge)
            .State.Should().Be("Blocked");
        BrokerOrderTerms.Describe("equity", Link, State, Report with { Accounts = [new("other")] }, Now, MaxAge)
            .State.Should().Be("Blocked");
        BrokerOrderTerms.Describe("equity", Link, State, null, Now, MaxAge).State.Should().Be("Evidence missing");
    }
}
