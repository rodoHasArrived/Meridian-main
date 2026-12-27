using FluentAssertions;
using Meridian.FinancialOperations.AccountingClose;
using Xunit;

namespace Meridian.Tests.FinancialOperations;

/// <summary>
/// Pins how a report-package evidence link is matched to a package, certification or period
/// identifier: the identifier must stand as a whole token, and the ends of the link count as
/// token boundaries.
/// </summary>
public sealed class AccountingReportPackageEvidenceIdentifierTests
{
    [Theory]
    [InlineData("pkg-2026-11", "pkg-2026-11")]
    [InlineData("pkg-2026-11/certification/cert-1", "pkg-2026-11")]
    [InlineData("evidence://report-package/pkg-2026-11", "pkg-2026-11")]
    [InlineData("evidence://report-package/pkg-2026-11/certification/cert-1", "pkg-2026-11")]
    [InlineData("evidence://report-package/PKG-2026-11?view=full", "pkg-2026-11")]
    [InlineData("package:pkg-2026-11,cert:cert-1", "cert-1")]
    public void EvidenceReferencesReportIdentifier_WholeToken_Matches(string link, string identifier)
    {
        AccountingReportPackageService.EvidenceReferencesReportIdentifier(link, identifier).Should().BeTrue();
    }

    [Theory]
    [InlineData("pkg-2026-110", "pkg-2026-11")]
    [InlineData("evidence://report-package/pkg-2026-110", "pkg-2026-11")]
    [InlineData("evidence://report-package/xpkg-2026-11", "pkg-2026-11")]
    [InlineData("evidence://report-package/other", "pkg-2026-11")]
    [InlineData("", "pkg-2026-11")]
    [InlineData("evidence://report-package/pkg-2026-11", "")]
    [InlineData("evidence://report-package/pkg-2026-11", "  ")]
    public void EvidenceReferencesReportIdentifier_PartialOrMissingToken_DoesNotMatch(string link, string identifier)
    {
        AccountingReportPackageService.EvidenceReferencesReportIdentifier(link, identifier).Should().BeFalse();
    }

    [Fact]
    public void EvidenceReferencesReportIdentifier_LaterWholeTokenAfterAPartialOne_Matches()
    {
        AccountingReportPackageService.EvidenceReferencesReportIdentifier(
            "evidence://xpkg-1/pkg-1", "pkg-1").Should().BeTrue();
    }
}
