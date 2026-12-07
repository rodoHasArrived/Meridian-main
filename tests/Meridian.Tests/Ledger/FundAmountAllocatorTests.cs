using FluentAssertions;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Ledger;

/// <summary>
/// Largest-remainder allocation. Expected splits are worked by hand: exact share, truncate to the
/// minor unit, then hand leftover cents to the largest remainders (ties by identifier).
/// </summary>
public sealed class FundAmountAllocatorTests
{
    [Fact]
    public void SharedExpense_SplitsSixtyForty_AndConservesTheSource()
    {
        // Fixture D: 10,000 at 60% / 40%.
        var result = Allocate(10_000m, "USD", ("investor-a", 60m), ("investor-b", 40m));

        Amounts(result).Should().Equal(6_000m, 4_000m);
        result.AllocatedTotal.Should().Be(10_000m);
        result.ResidualUnitsDistributed.Should().Be(0);
        result.Method.Should().Be("largest-remainder-v1");
    }

    [Fact]
    public void FractionalCent_GoesToTheFirstIdentifierOnATie_WhateverTheInputOrder()
    {
        // 100.00 / 3 = 33.333...: each truncates to 33.33, one cent is left, the tie goes to "a".
        var forward = Allocate(100m, "USD", ("a", 1m), ("b", 1m), ("c", 1m));
        var reversed = Allocate(100m, "USD", ("c", 1m), ("b", 1m), ("a", 1m));

        Amounts(forward).Should().Equal(33.34m, 33.33m, 33.33m);
        reversed.Lines.Should().BeEquivalentTo(forward.Lines, options => options.WithStrictOrdering());
        forward.Lines[0].ResidualUnits.Should().Be(1);
        forward.Lines[0].ExactAmount.Should().BeApproximately(33.3333333333m, 0.0000000001m);
    }

    [Fact]
    public void LargestRemainder_NotLastLinePlug_ReceivesTheResidual()
    {
        // Exact 0.333 / 0.333 / 0.334 truncate to 0.33 each; remainders .003/.003/.004, so "c" gets the cent.
        var result = Allocate(1m, "USD", ("a", 0.333m), ("b", 0.333m), ("c", 0.334m));

        Amounts(result).Should().Equal(0.33m, 0.33m, 0.34m);
    }

    [Fact]
    public void SeveralResidualCents_AreHandedOutOneEach()
    {
        // 0.05 = 5 cents; 5/3 = 1.67 each, truncate to 1; two cents left go to "a" and "b".
        var result = Allocate(0.05m, "USD", ("a", 1m), ("b", 1m), ("c", 1m));

        Amounts(result).Should().Equal(0.02m, 0.02m, 0.01m);
        result.ResidualUnitsDistributed.Should().Be(2);
    }

    [Fact]
    public void NegativeSource_SplitsWithTheSameSign()
    {
        var result = Allocate(-100m, "USD", ("a", 1m), ("b", 1m), ("c", 1m));

        Amounts(result).Should().Equal(-33.34m, -33.33m, -33.33m);
        result.AllocatedTotal.Should().Be(-100m);
    }

    [Fact]
    public void ZeroDecimalCurrency_AllocatesWholeYen()
    {
        var result = Allocate(1_000m, "JPY", ("a", 1m), ("b", 1m), ("c", 1m));

        result.Decimals.Should().Be(0);
        Amounts(result).Should().Equal(334m, 333m, 333m);
    }

    [Fact]
    public void SubCentSource_IsRoundedOnce_AndTheDifferenceIsReported()
    {
        var result = Allocate(10.005m, "USD", ("a", 1m), ("b", 1m));

        result.AllocatableAmount.Should().Be(10.01m);
        result.SourceRoundingDifference.Should().Be(-0.005m);
        Amounts(result).Should().Equal(5.01m, 5.00m);
    }

    [Fact]
    public void ZeroBasisParticipant_ReceivesNothing()
    {
        var result = Allocate(500m, "USD", ("a", 0m), ("b", 3m), ("c", 1m));

        Amounts(result).Should().Equal(0m, 375m, 125m);
    }

    [Theory]
    [InlineData("dup")]
    [InlineData("zero")]
    [InlineData("negative")]
    public void InvalidParticipants_AreRefused(string kind)
    {
        (string, decimal)[] participants = kind switch
        {
            "dup" => [("a", 1m), ("a", 1m)],
            "zero" => [("a", 0m), ("b", 0m)],
            _ => [("a", -1m), ("b", 2m)],
        };

        FluentActions.Invoking(() => Allocate(100m, "USD", participants)).Should().Throw<ArgumentException>();
    }

    private static FundAmountAllocationResult Allocate(decimal amount, string currency, params (string Id, decimal Basis)[] participants) =>
        FundAmountAllocator.Allocate(new("expense-2026-11", amount, currency, "agreed-percentage",
            participants.Select(participant => new FundAmountAllocationParticipant(participant.Id, participant.Basis)).ToArray()));

    private static decimal[] Amounts(FundAmountAllocationResult result) => result.Lines.Select(line => line.AllocatedAmount).ToArray();
}
