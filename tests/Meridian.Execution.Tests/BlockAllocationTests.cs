using Meridian.Execution.Allocation;
using Xunit;

namespace Meridian.Execution.Tests;

public sealed class BlockAllocationTests
{
    private static AllocationResult Allocate(AllocationRule rule, long quantity = 1, decimal price = 1m) =>
        new ProportionalAllocationEngine().Allocate("ABC", quantity, price, rule, DateTimeOffset.UnixEpoch);

    [Fact]
    public void EqualRemaindersUseOrdinalDestinationEvenWhenInsertedInReverse()
    {
        var result = Allocate(AllocationRule.EqualWeight("tie", ["B", "A"]));
        Assert.Equal(1, result.Slices.Single(s => s.DestinationId == "A").AllocatedQuantity);
        Assert.Equal(0, result.Slices.Single(s => s.DestinationId == "B").AllocatedQuantity);
    }

    [Fact]
    public void RemaindersCanDifferEvenWhenTheDisplayedWeightsAreEqual()
    {
        var rule = AllocationRule.Create("near", new Dictionary<string, decimal>
        {
            ["A"] = 1m,
            ["Z"] = 1.0000000000000000000000000001m
        });
        var result = Allocate(rule);
        Assert.All(result.Slices, s => Assert.Equal(0.5m, s.AllocatedWeight));
        Assert.Equal(1, result.Slices.Single(s => s.DestinationId == "Z").AllocatedQuantity);
    }

    [Fact]
    public void QuantitiesAboveBinaryPrecisionConserveEveryUnit()
    {
        var result = Allocate(AllocationRule.EqualWeight("whole", ["A", "B"]), long.MaxValue, 0.01m);
        Assert.Equal(4_611_686_018_427_387_904L, result.Slices.Single(s => s.DestinationId == "A").AllocatedQuantity);
        Assert.Equal(4_611_686_018_427_387_903L, result.Slices.Single(s => s.DestinationId == "B").AllocatedQuantity);
        Assert.Equal(result.TotalGrossValue, result.Slices.Sum(s => s.ProRataValue));
        Assert.True(result.IsBalanced);
    }

    [Fact]
    public void AnOffByOneResultIsUnbalanced()
    {
        var result = Allocate(AllocationRule.EqualWeight("single", ["X"]), 10);
        Assert.False((result with { TotalQuantity = 9 }).IsBalanced);
        Assert.False((result with { TotalQuantity = 11 }).IsBalanced);
    }

    [Fact]
    public void TiesUsePriorityThenOrdinalAndDiscloseWhichUnitsWereResidual()
    {
        var rule = AllocationRule.EqualWeight("ranked", ["Z", "M", "A", "B"]) with { RemainderPriority = ["M", "Z"] };
        var result = Allocate(rule, 7, 1.25m);
        Assert.Equal(["A", "B", "M", "Z"], result.Slices.Select(s => s.DestinationId));
        Assert.Equal([2L, 1L, 2L, 2L], result.Slices.Select(s => s.AllocatedQuantity));
        Assert.Equal([true, false, true, true], result.Slices.Select(s => s.ReceivedResidualUnit));
        Assert.Equal(new int?[] { null, null, 1, 2 }, result.Slices.Select(s => s.RemainderPriority));
        Assert.Equal(8.75m, result.Slices.Sum(s => s.ProRataValue));
        Assert.Equal(1, Allocate(rule).Slices.Single(s => s.DestinationId == "M").AllocatedQuantity);
    }

    [Fact]
    public void NoPriorityCanOverruleALargerRemainderOrGiveAZeroWeightAUnit()
    {
        var rule = AllocationRule.Create("ranked", new Dictionary<string, decimal>
        {
            ["A"] = 0,
            ["B"] = 0.0001m,
            ["C"] = 0.00020m
        }) with
        { RemainderPriority = ["A", "B"] };
        var result = Allocate(rule);
        Assert.Equal([0L, 0L, 1L], result.Slices.Select(s => s.AllocatedQuantity));
    }

    [Fact]
    public void LargeWeightsNeverRequireADecimalSum()
    {
        var rule = AllocationRule.Create("large", new Dictionary<string, decimal>
        {
            ["Z"] = decimal.MaxValue,
            ["A"] = decimal.MaxValue,
            ["B"] = 0.0000000000000000000000000001m
        });
        Assert.Equal(0.5m, rule.NormalizedWeights()["Z"]);
        var result = Allocate(rule, 3);
        Assert.Equal([2L, 0L, 1L], result.Slices.Select(s => s.AllocatedQuantity));
    }

    [Fact]
    public void AMonetaryProductThatWouldSilentlyLosePrecisionIsRejected()
    {
        var rule = AllocationRule.EqualWeight("two", ["A", "B"]);
        Assert.Throws<OverflowException>(() => Allocate(rule, 2, 7.9000000000000000000000000001m));
        Assert.Throws<OverflowException>(() => Allocate(rule, 2, decimal.MaxValue));
    }

    [Fact]
    public void ExactIndividualProductsCanStillLoseAPennyWhenAdded()
    {
        var rule = AllocationRule.EqualWeight("sum", Enumerable.Range(0, 10).Select(i => $"S{i}"));
        const decimal price = 300000000000000000000000000.01m;
        Assert.NotEqual(10 * price, Enumerable.Repeat(price, 10).Sum());
        Assert.Throws<OverflowException>(() => Allocate(rule, 10, price));
    }

    [Fact]
    public void BlockFillRequiresAPositivePriceBeforeAnySleeveReceivesAnAllocation()
    {
        var rule = AllocationRule.EqualWeight("single", ["A"]);
        Assert.Throws<ArgumentOutOfRangeException>(() => Allocate(rule, 1, 0m));
        Assert.Throws<ArgumentOutOfRangeException>(() => Allocate(rule, 1, -1m));
    }

    [Fact]
    public void UnknownRepeatedAndInvalidIdsAreRejectedEvenOnDirectRules()
    {
        var rule = AllocationRule.EqualWeight("single", ["A"]);
        Assert.Throws<ArgumentException>(() => Allocate(rule with { RemainderPriority = ["a"] }));
        Assert.Throws<ArgumentException>(() => Allocate(rule with { RemainderPriority = ["A", "A"] }));
        Assert.Throws<ArgumentException>(() => Allocate(rule with { SliceWeights = new Dictionary<string, decimal> { ["A "] = 1 } }));
        Assert.Throws<ArgumentException>(() => AllocationRule.EqualWeight("bad", [" "]));
    }

    [Fact]
    public void CaseOnlyAliasesWouldCollideInFundLedgerSnapshots()
    {
        var weights = new Dictionary<string, decimal> { ["A"] = 1m, ["a"] = 1m };
        Assert.Throws<ArgumentException>(() => AllocationRule.Create("alias", weights));
        Assert.Throws<ArgumentException>(() => Allocate(new AllocationRule(Guid.NewGuid(), "alias", weights), 2, 100m));
    }

    [Fact]
    public void FactoryAndTiePriorityRetainTheSuppliedOrderAcrossCallerMutations()
    {
        var weights = new Dictionary<string, decimal> { ["A"] = 1m, ["B"] = 1m };
        string[] priority = ["B"];
        var rule = AllocationRule.Create("freeze", weights) with { RemainderPriority = priority };
        weights["B"] = 0;
        priority[0] = "A";
        Assert.Equal(1, Allocate(rule).Slices.Single(s => s.DestinationId == "B").AllocatedQuantity);
    }

    [Fact]
    public void SmallIntegerLatticesMatchAnIndependentMinimumSquaredErrorAssignment()
    {
        // Among all integer triples summing to the block, minimize squared quota error.
        // Enumerating A and B backwards makes the first minimum the ordinal tie winner.
        for (var a = 0; a <= 4; a++)
            for (var b = 0; b <= 4; b++)
                for (var c = 0; c <= 4; c++)
                {
                    var sum = a + b + c;
                    if (sum == 0)
                        continue;
                    var rule = AllocationRule.Create("small", new Dictionary<string, decimal>
                    {
                        ["C"] = c / 100m,
                        ["B"] = b / 100m,
                        ["A"] = a / 100m
                    });
                    for (var n = 1; n <= 12; n++)
                    {
                        var best = int.MaxValue;
                        long[] winner = [];
                        for (var i = n; i >= 0; i--)
                            for (var j = n - i; j >= 0; j--)
                            {
                                var k = n - i - j;
                                var error = Square(i * sum - n * a) + Square(j * sum - n * b) + Square(k * sum - n * c);
                                if (error < best)
                                {
                                    best = error;
                                    winner = [i, j, k];
                                }
                            }
                        var result = Allocate(rule, n, 0.01m);
                        Assert.Equal(winner, result.Slices.Select(s => s.AllocatedQuantity));
                        Assert.Equal(n * 0.01m, result.Slices.Sum(s => s.ProRataValue));
                    }
                }

        static int Square(int value) => value * value;
    }
}
