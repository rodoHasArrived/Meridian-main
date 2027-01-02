using FluentAssertions;
using Meridian.FSharp.Ledger;

namespace Meridian.Tests.Ui;

public sealed class TransferMatchingTests
{
    private static readonly Guid[] Accounts = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
    private static readonly DateOnly[] Dates = [new(2026, 7, 1), new(2026, 7, 31)];

    private static TransferLeg Leg(int account, string id, decimal amount, int day = 10) =>
        new(Accounts[account], id, new(2026, 7, day), amount, "USD", TransferEvidence.Declared);

    [Fact]
    public void UniqueCompletePairing_AgreesWithExhaustiveAssignmentAcrossAccountsAndDates()
    {
        // For six transfers, each in any of three accounts on either of two dates, try
        // all six permutations of recipients. This oracle never uses the graph algorithm.
        int[][] assignments = [[3, 4, 5], [3, 5, 4], [4, 3, 5], [4, 5, 3], [5, 3, 4], [5, 4, 3]];
        var legs = new TransferLeg[6];
        for (int sample = 0; sample < 46_656; sample++)
        {
            var state = sample;
            for (int i = 0; i < legs.Length; i++, state /= 6)
                legs[i] = Leg(state % 3, $"leg-{i}", i < 3 ? -100m : 100m, state % 6 < 3 ? 10 : 16);

            var possible = assignments.Where(order => Enumerable.Range(0, 3).All(i =>
                legs[i].AccountId != legs[order[i]].AccountId
                && Math.Abs(legs[i].Date.DayNumber - legs[order[i]].Date.DayNumber) <= 5)).ToArray();
            var result = TransferMatching.Classify("USD", Accounts, Dates, legs);
            Assert.Equal(possible.Length == 1, result.All(row => row.Treatment == FlowTreatment.Internal));
            for (int i = 0; i < legs.Length; i++)
            {
                var j = result[i].Counterparty;
                if (j >= 0)
                    Assert.Equal(i, result[j].Counterparty);
                if (possible.Length == 1 && i < 3)
                    Assert.Equal(possible[0][i], j);
            }
        }
    }

    [Fact]
    public void CompetingTransfersAndSplits_CannotUseOneObservationTwice()
    {
        TransferLeg[] legs = [Leg(0, "out", -100m), Leg(0, "out2", -100m), Leg(1, "in", 100m),
            Leg(1, "split", -200m), Leg(0, "part1", 110m), Leg(2, "part2", 90m)];
        var result = TransferMatching.Classify("USD", Accounts, Dates, legs);
        result.Should().OnlyContain(row => row.Counterparty == -1);
        result[..3].Should().OnlyContain(row => row.Treatment == FlowTreatment.Ambiguous);
        result[3..].Should().OnlyContain(row => row.Treatment == FlowTreatment.MissingCounterparty);
    }

    [Fact]
    public void AmbiguousComponent_DoesNotDisturbUnrelatedPairOfSameAmount()
    {
        TransferLeg[] legs = [Leg(0, "a", -100m), Leg(1, "b", -100m), Leg(2, "c", 100m),
            Leg(2, "d", 100m), Leg(0, "e", -100m, 25), Leg(1, "f", 100m, 26)];
        var result = TransferMatching.Classify("USD", Accounts, Dates, legs);
        result[..4].Should().OnlyContain(row => row.Treatment == FlowTreatment.Ambiguous && row.Counterparty == -1);
        result[4..].Should().OnlyContain(row => row.Treatment == FlowTreatment.Internal);
    }

    [Fact]
    public void DuplicateOutsideObservation_CannotSupplyAnInternalOrExternalMatch()
    {
        TransferLeg[] legs = [Leg(0, "out", -100m), Leg(2, "in", 100m), Leg(2, "in", 100m)];
        var result = TransferMatching.Classify("USD", Accounts[..2], Dates, legs);
        result[0].Treatment.Should().Be(FlowTreatment.Ambiguous);
        result[1..].Should().OnlyContain(row => row.Treatment == FlowTreatment.OutsideScope);
    }

    [Fact]
    public void MissingIdentityZeroOrWrongUnit_CannotSupplyEvidence()
    {
        TransferLeg[] legs = [Leg(0, " ", -100m), Leg(1, "empty", 0m),
            new(Accounts[2], "foreign", new(2026, 7, 11), 100m, "EUR", TransferEvidence.Declared)];
        TransferMatching.Classify("USD", Accounts, Dates, legs)
            .Should().OnlyContain(row => row.Treatment == FlowTreatment.InvalidEvidence);
    }

    [Fact]
    public void DenseEqualTransfers_ExhaustTheBudgetWithoutAnyPartialPairing()
    {
        var legs = Enumerable.Range(0, 1_000).Select(i => Leg(i % 2, $"leg-{i}", i % 2 == 0 ? -100m : 100m)).ToArray();
        TransferMatching.Classify("USD", Accounts, Dates, legs)
            .Should().OnlyContain(row => row.Treatment == FlowTreatment.SearchLimit && row.Counterparty == -1);
    }

    private static TransferLeg[] Dense(int day) => Enumerable.Range(0, 600)
        .Select(i => Leg(i % 2, $"dense-{i}", i % 2 == 0 ? -100m : 100m, day)).ToArray();

    [Theory]
    [InlineData(511, FlowTreatment.Ambiguous)]
    [InlineData(512, FlowTreatment.SearchLimit)]
    public void CompleteGraph_PreservesInclusiveComparisonCutoff(int count, FlowTreatment expected)
    {
        var result = TransferMatching.Classify("USD", Accounts, Dates, Dense(10)[..count]);
        result.Should().OnlyContain(row => row.Treatment == expected && row.Counterparty == -1);
    }

    [Theory]
    [InlineData(4)] // Six-day gap
    [InlineData(10)] // Same day, opposite direction between the two accounts
    [InlineData(16)]
    public void DenseComponent_DoesNotSpendAnotherPairsBudget(int day)
    {
        TransferLeg[] legs = [Leg(1, "out", -100m), .. Dense(day), Leg(0, "in", 100m)];
        foreach (var input in new[] { legs, legs.Reverse().ToArray() })
        {
            var result = TransferMatching.Classify("USD", Accounts, Dates, input);
            result[1..^1].Should().OnlyContain(d => d.Treatment == FlowTreatment.SearchLimit && d.Counterparty == -1);
            result[0].Treatment.Should().Be(FlowTreatment.Internal);
            result[^1].Treatment.Should().Be(FlowTreatment.Internal);
            result[0].Counterparty.Should().Be(input.Length - 1);
            result[^1].Counterparty.Should().Be(0);
        }
    }

    [Fact]
    public void FiveDayChain_ConnectedToDenseHistory_CannotPublishAPartialPair()
    {
        TransferLeg[] legs = [.. Dense(1), Leg(0, "a", -100m, 6), Leg(1, "b", 100m, 11),
            Leg(0, "c", -100m, 16), Leg(1, "d", 100m, 21)];
        DateOnly[] period = [new(2026, 7, 15), Dates[^1]];
        var result = TransferMatching.Classify("USD", Accounts, period, legs);
        result[..^2].Should().OnlyContain(d => d.Treatment == FlowTreatment.OutsideScope);
        result[^2..].Should().OnlyContain(d => d.Treatment == FlowTreatment.SearchLimit && d.Counterparty == -1);
    }

    [Fact]
    public void RemoteDuplicate_InAnotherCategoryAndAmount_StillDisputesTheMeasuredPair()
    {
        TransferLeg[] legs = [Leg(0, "shared", -100m), Leg(1, "shared", 100m),
            new(Accounts[0], "shared", Dates[0].AddYears(-3), 10m, "USD", TransferEvidence.OtherCapital)];
        var result = TransferMatching.Classify("USD", Accounts, Dates, legs);
        result.Select(d => d.Treatment).Should().Equal(FlowTreatment.DuplicateIdentity,
            FlowTreatment.Ambiguous, FlowTreatment.OutsideScope);
        result.Should().OnlyContain(d => d.Counterparty == -1);
    }

    [Fact]
    public void CancelledSearch_ThrowsBeforePublishingDecisions()
    {
        var token = new CancellationToken(canceled: true);
        var error = Assert.Throws<OperationCanceledException>(() =>
            TransferMatching.ClassifyLinkedWithCancellation("USD", Accounts, Dates, Dense(10), [], token));
        error.CancellationToken.Should().Be(token);
    }
}
