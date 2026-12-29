using FluentAssertions;
using Meridian.Contracts.Workstation;

namespace Meridian.Contracts.UnitTests.Contracts;

public sealed class ReconciliationMonetaryTotalCompletenessTests
{
    [Fact]
    public void ComparisonDirectionRequiresConsistentSignedEvidence()
    {
        ReconciliationBreakMeasureDto cash = new(ReconciliationBreakMeasureKindDto.Value, 120000m, 120500m, 500m, 1m, "USD");
        cash.WithComparisonBasis(true).ComparisonBasis.Should().Be("Statement minus ledger");
        cash.WithComparisonBasis(false).ComparisonBasis.Should().Be("Actual minus expected");
        (cash with { Variance = -500m }).WithComparisonBasis(false).ComparisonBasis.Should().Be("Expected minus actual");
        (cash with { Variance = 499m }).WithComparisonBasis(false).ComparisonBasis.Should().BeNull();
        (cash with { Expected = null }).WithComparisonBasis(true).ComparisonBasis.Should().BeNull();
        (cash with { Expected = decimal.MinValue }).WithComparisonBasis(true).ComparisonBasis.Should().BeNull();
        (cash.WithComparisonBasis(true) with { Expected = null }).WithComparisonBasis(true).ComparisonBasis.Should().BeNull();
        (cash with { Expected = 0.01m, Actual = decimal.MaxValue, Variance = decimal.MaxValue })
            .WithComparisonBasis(true).ComparisonBasis.Should().BeNull();
        cash.ComparisonBasis.Should().BeNull();
    }

    [Fact]
    public void KnownMoneyCannotHideAnotherUnavailableMonetaryDimensionInTheSameBreak()
    {
        ReconciliationBreakMeasureDto known = new(ReconciliationBreakMeasureKindDto.Value, 100m, 102m, 2m, .01m, "USD");
        ReconciliationBreakMeasureDto missing = new(ReconciliationBreakMeasureKindDto.CostBasis, null, null, null, .01m,
            "EUR", "Historical cost evidence unavailable.");
        ReconciliationBreakDto item = new("synthetic", "Synthetic", ReconciliationBreakCategory.ClassificationGap,
            ReconciliationBreakStatus.Open, "source", 100m, 102m, 2m, ReconciliationBreakSeverity.Medium,
            "Missing cost evidence", null, null, Measures: [known, missing]);

        var result = ReconciliationMonetaryTotal.FromBreaks([item]);

        result.Amount.Should().BeNull();
        result.Currency.Should().BeNull();
        result.UnavailableReason.Should().NotBeNullOrWhiteSpace();
    }
}
