using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Unit")]
public sealed class SecurityIssuerConventionRuleTests
{
    [Fact]
    public async Task OneBondUnlikeTheIssuersOthers_IsReportedAsInfo_WithTheMajorityConvention()
    {
        var odd = Bond("ACME Corp.", "ACT/360", "Quarterly");
        var report = await ScanAsync([odd, .. Peers(5, "Acme Corp", "30/360", "SemiAnnual")]);

        var findings = report.Violations.Where(IsConventionFinding).ToArray();
        findings.Select(static finding => (finding.SecurityId, finding.RuleId, finding.FieldPath)).Should().BeEquivalentTo(new[]
        {
            (odd.SecurityId, "IC001", "assetSpecificTerms.dayCount"),
            (odd.SecurityId, "IC002", "assetSpecificTerms.paymentFrequency")
        });
        findings.Should().OnlyContain(static finding => finding.Severity == DataQualityRuleSeverity.Info);
        findings.Single(static finding => finding.RuleId == "IC001").Message.Should()
            .Contain("5 of this issuer's 5 other active USD Bond securities").And.Contain("30/360");
    }

    [Fact]
    public async Task SpellingsOfOneConvention_AreNotADifference()
    {
        var report = await ScanAsync([Bond("Acme Corp", "Thirty360", "Semi-Annual"), .. Peers(5, "Acme Corp", "30/360", "SemiAnnual")]);

        report.Violations.Should().NotContain(finding => IsConventionFinding(finding));
    }

    [Fact]
    public async Task TooFewPeers_NoClearMajority_OrAnotherGroup_ReportsNothing()
    {
        var report = await ScanAsync(
        [
            // Only three others.
            Bond("Small Issuer", "ACT/360", "SemiAnnual"), .. Peers(3, "Small Issuer", "30/360", "SemiAnnual"),
            // Three of four others agree: 75%.
            Bond("Mixed Issuer", "ACT/360", "SemiAnnual"), Bond("Mixed Issuer", "ACT/ACT", "SemiAnnual"), .. Peers(3, "Mixed Issuer", "30/360", "SemiAnnual"),
            // A euro bond, a floater and a deactivated bond are not comparable with the fixed dollar bonds.
            Bond("Big Issuer", "ACT/ACT", "Annual", currency: "EUR"),
            Bond("Big Issuer", "ACT/360", "Quarterly", couponType: "Floating"),
            Bond("Big Issuer", "ACT/365F", "Annual") with { Status = SecurityStatusDto.Inactive },
            .. Peers(6, "Big Issuer", "30/360", "SemiAnnual")
        ]);

        report.Violations.Should().NotContain(finding => IsConventionFinding(finding));
    }

    [Fact]
    public async Task AnInfoFinding_OpensNoExceptionCase()
    {
        var odd = Bond("Acme Corp", "ACT/360", "SemiAnnual");
        var report = await ScanAsync([odd, .. Peers(4, "Acme Corp", "30/360", "SemiAnnual")]);
        report.Violations.Should().Contain(finding => finding.RuleId == "IC001");
        var quality = Substitute.For<ISecurityMasterDataQualityService>();
        quality.GetLatestReportAsync(Arg.Any<CancellationToken>()).Returns(report);
        var conflicts = Substitute.For<ISecurityMasterConflictService>();
        conflicts.GetOpenConflictsAsync(Arg.Any<CancellationToken>()).Returns([]);
        IReadOnlyList<SecurityMasterExceptionObservation>? observed = null;
        var cases = Substitute.For<ISecurityMasterExceptionCaseStore>();
        cases.SyncAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Do<IReadOnlyList<SecurityMasterExceptionObservation>>(items => observed = items),
            Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(new SecurityMasterExceptionSyncResult(0, 0, 0));

        await new SecurityMasterExceptionCaseSync(cases, conflicts, quality).SyncAsync();

        observed.Should().NotBeNull();
        observed!.Should().NotContain(item => item.RuleCode == "IC001");
        observed.Should().HaveCount(report.Violations.Count(static finding => finding.Severity != DataQualityRuleSeverity.Info));
    }

    private static bool IsConventionFinding(DataQualityRuleViolationDto finding)
        => finding.RuleId.StartsWith("IC", StringComparison.Ordinal);

    private static async Task<SecurityMasterQualityReportDto> ScanAsync(SecurityProjectionRecord[] securities)
    {
        var store = Substitute.For<ISecurityMasterStore>();
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(securities);
        return await new SecurityMasterDataQualityService(
            store, Substitute.For<ISecurityMasterQualityReportStore>(), NullLogger<SecurityMasterDataQualityService>.Instance).RunQualityChecksAsync();
    }

    private static IEnumerable<SecurityProjectionRecord> Peers(int count, string issuer, string dayCount, string frequency)
        => Enumerable.Range(0, count).Select(_ => Bond(issuer, dayCount, frequency));

    private static SecurityProjectionRecord Bond(string issuer, string dayCount, string frequency, string currency = "USD", string couponType = "Fixed")
        => new(
            Guid.NewGuid(), "Bond", SecurityStatusDto.Active, $"{issuer} 4.25% 2033", currency, "Isin", "US0000000001",
            JsonSerializer.SerializeToElement(new { currency }),
            JsonSerializer.SerializeToElement(new
            {
                termsFormat = "flat",
                maturity = "2033-06-15",
                issueDate = "2023-06-15",
                couponType,
                couponRate = 4.25m,
                isCallable = false,
                subclass = "Corporate",
                issuerName = issuer,
                dayCount,
                paymentFrequency = frequency
            }),
            JsonSerializer.SerializeToElement(new { }), 1, DateTimeOffset.UtcNow.AddDays(-30), null, [], []);
}
