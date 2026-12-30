using FluentAssertions;
using Meridian.FSharp.Ledger;
using Meridian.Strategies.Services;

namespace Meridian.Tests.Strategies;

public sealed class GovernanceExceptionServiceTests
{
    [Theory]
    [InlineData(null, "amount_mismatch", -10000, GovernanceExceptionSeverity.Medium)]
    [InlineData("", "amount_mismatch", 10001, GovernanceExceptionSeverity.High)]
    [InlineData(" ", "amount_mismatch", -50000, GovernanceExceptionSeverity.High)]
    [InlineData(null, "amount_mismatch", -50001, GovernanceExceptionSeverity.Critical)]
    [InlineData(null, "missing_ledger_coverage", 100000, GovernanceExceptionSeverity.High)]
    [InlineData(null, "missing_ledger_coverage", -100001, GovernanceExceptionSeverity.Critical)]
    [InlineData(null, "missing_portfolio_coverage", -100001, GovernanceExceptionSeverity.High)]
    [InlineData(null, "currency_mismatch", 100000, GovernanceExceptionSeverity.Medium)]
    [InlineData(null, "currency_mismatch", 100001, GovernanceExceptionSeverity.Critical)]
    [InlineData("low", "amount_mismatch", 100001, GovernanceExceptionSeverity.Info)]
    [InlineData(" Low ", "amount_mismatch", 100001, GovernanceExceptionSeverity.Info)]
    [InlineData("Low", "amount_mismatch", 100001, GovernanceExceptionSeverity.Low)]
    public void IngestBreaks_UsesVarianceOnlyForMissingSeverity(
        string? severity, string category, int variance, GovernanceExceptionSeverity expected)
    {
        var result = new PortfolioLedgerCheckResultDto
        {
            Category = category,
            Severity = severity!,
            Variance = variance
        };

        var created = new GovernanceExceptionService().IngestBreaks(
            Guid.Empty, "portfolio", [result], DateTimeOffset.UnixEpoch);

        created.Should().ContainSingle().Which.Severity.Should().Be(expected);
    }

    [Fact]
    public void IngestBreaks_ShouldPreservePartialAndOpenBreakSemanticsForGovernanceConsumers()
    {
        var service = new GovernanceExceptionService();
        var runId = Guid.NewGuid();
        var asOf = new DateTimeOffset(2026, 3, 21, 16, 30, 0, TimeSpan.Zero);

        var created = service.IngestBreaks(
            runId,
            "portfolio-1",
            [
                new PortfolioLedgerCheckResultDto
                {
                    CheckId = "partial-break",
                    Label = "Cash timing drift",
                    IsMatch = false,
                    Category = "partial_match",
                    Status = "partial_match",
                    MissingSource = "unknown",
                    ExpectedSource = "portfolio",
                    ActualSource = "ledger",
                    ExpectedAmount = 750m,
                    ActualAmount = 750m,
                    HasExpectedAmount = true,
                    HasActualAmount = true,
                    Variance = 0m,
                    Reason = "Timing drift 5760 minute(s)",
                    Severity = "Low",
                    ExpectedAsOf = asOf,
                    ActualAsOf = asOf.AddDays(4),
                    HasExpectedAsOf = true,
                    HasActualAsOf = true
                },
                new PortfolioLedgerCheckResultDto
                {
                    CheckId = "open-break",
                    Label = "Net equity mismatch",
                    IsMatch = false,
                    Category = "amount_mismatch",
                    Status = "open",
                    MissingSource = "unknown",
                    ExpectedSource = "portfolio",
                    ActualSource = "ledger",
                    ExpectedAmount = 1000m,
                    ActualAmount = 900m,
                    HasExpectedAmount = true,
                    HasActualAmount = true,
                    Variance = -100m,
                    Reason = "Amounts differ beyond the configured tolerance.",
                    Severity = "High",
                    ExpectedAsOf = asOf,
                    ActualAsOf = asOf,
                    HasExpectedAsOf = true,
                    HasActualAsOf = true
                },
                new PortfolioLedgerCheckResultDto
                {
                    CheckId = "matched-break",
                    Label = "Exact match",
                    IsMatch = true,
                    Category = "matched",
                    Status = "matched",
                    MissingSource = "unknown",
                    ExpectedSource = "portfolio",
                    ActualSource = "ledger",
                    ExpectedAmount = 100m,
                    ActualAmount = 100m,
                    HasExpectedAmount = true,
                    HasActualAmount = true,
                    Variance = 0m,
                    Reason = "Comparison satisfied all configured checks.",
                    Severity = "Info",
                    ExpectedAsOf = asOf,
                    ActualAsOf = asOf,
                    HasExpectedAsOf = true,
                    HasActualAsOf = true
                }
            ],
            asOf);

        created.Should().HaveCount(2);
        created.Should().ContainSingle(exception =>
            exception.CheckId == "partial-break" &&
            exception.Category == "partial_match" &&
            exception.Severity == GovernanceExceptionSeverity.Low);
        created.Should().ContainSingle(exception =>
            exception.CheckId == "open-break" &&
            exception.Category == "amount_mismatch" &&
            exception.Severity == GovernanceExceptionSeverity.High);
    }
}
