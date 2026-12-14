using FluentAssertions;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

public sealed class LedgerSourceEventDuplicateClassifierTests
{
    private static readonly Guid Book = Guid.NewGuid();
    private static readonly Guid Loan = Guid.NewGuid();

    [Fact]
    public void OneOriginatingWithAnAdjustment_IsAFollowUp()
        => LedgerSourceEventDuplicateClassifier.Classify([(Book, "Originating"), (Loan, "Adjustment")])
            .Should().Be(LedgerSourceEventDuplicateKind.OneOriginatingWithFollowUps);

    [Fact]
    public void TwoOriginatingUnderDifferentAggregates_IsTheCaseABookScopedIndexWouldRefuse()
        => LedgerSourceEventDuplicateClassifier.Classify([(Book, "Originating"), (Loan, "Originating")])
            .Should().Be(LedgerSourceEventDuplicateKind.MultipleOriginatingAcrossAggregates);

    [Fact]
    public void TwoOriginatingUnderOneAggregate_NeedsInvestigation()
        => LedgerSourceEventDuplicateClassifier.Classify([(Book, "Originating"), (Book, "Originating")])
            .Should().Be(LedgerSourceEventDuplicateKind.MultipleOriginatingOneAggregate);

    [Fact]
    public void OnlyFollowUps_HaveNoOriginating()
        => LedgerSourceEventDuplicateClassifier.Classify([(Book, "Adjustment"), (Loan, "ClosingEntry")])
            .Should().Be(LedgerSourceEventDuplicateKind.NoOriginating);
}
