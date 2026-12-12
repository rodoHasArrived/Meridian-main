using FluentAssertions;
using Meridian.Backtesting.StrategyBuilder;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>Protects against equating a common terminal P&amp;L with the same risk or fills.</summary>
public sealed class StrategyBuilderProviderImpactTests
{
    private static readonly DateOnly Day = new(2025, 1, 6);

    [Fact]
    public void Measure_UnorderedPathsWithEqualExtremes_UsesFirstTieAndPreservesDirection()
    {
        var first = Run([new(Day.AddDays(2), 100), new(Day, 100), new(Day.AddDays(1), 80)]);
        var second = Run([new(Day, 80), new(Day.AddDays(1), 100), new(Day.AddDays(2), 100)]);
        var result = StrategyBuilderProviderImpact.Measure(first, second, default);

        result.SharedDates.Should().Be(3);
        result.DifferentDates.Should().Be(2);
        result.WidestDifference.Should().Be(new StrategyBuilderEquityGap(Day, 100, 80));
        result.FirstDifference.Should().Be(result.WidestDifference);
        result.WidestDifference!.Difference.Should().Be(-20m);
        result.LastShared!.Difference.Should().Be(0m);
        result.NeedsReview.Should().BeTrue();
        result.Incomplete.Should().BeFalse();
    }

    [Fact]
    public void Measure_MissingAndDuplicateDates_ExcludesAmbiguityWithoutFillingGaps()
    {
        var first = Run([new(Day, 50), new(Day, 60), new(Day.AddDays(1), 75)]);
        var second = Run([new(Day, 60), new(Day.AddDays(2), 70)]);
        var result = StrategyBuilderProviderImpact.Measure(first, second, default);

        result.Should().BeEquivalentTo(new { SharedDates = 0, AmbiguousDates = 1, FirstOnlyDates = 1, SecondOnlyDates = 1 });
        result.WidestDifference.Should().BeNull();
        result.LastShared.Should().BeNull();
        result.FirstMaxDrawdown.Should().BeNull();
        result.NeedsReview.Should().BeTrue();
        result.Incomplete.Should().BeTrue();
    }

    [Fact]
    public void Measure_PartialInstrumentSessionAndWeekendSnapshot_LeavesOnlyTheObservedSession()
    {
        var first = Run([new(Day, 100), new(Day.AddDays(1), 95)]);
        var second = first with
        {
            Equity = [new(Day, 100), new(Day.AddDays(1), 97), new(Day.AddDays(5), 97)],
            Daily = first.Daily! with
            {
                Closes = new Dictionary<string, IReadOnlyList<decimal?>> { ["X"] = [100m, 90m], ["Y"] = [50m, null] }
            }
        };
        var result = StrategyBuilderProviderImpact.Measure(first, second, default);

        result.SharedDates.Should().Be(1);
        result.LastShared!.Date.Should().Be(Day);
        result.AmbiguousDates.Should().Be(1);
        result.SecondOnlyDates.Should().Be(0);
        result.DifferentDates.Should().Be(0);
        result.NeedsReview.Should().BeTrue();
    }

    [Fact]
    public void Measure_ReorderedRepeatedFills_AccountsForMultiplicityAndCommissionOnce()
    {
        var x = new StrategyBuilderFill(Day, "X", 2, 100m, 1m);
        var y = new StrategyBuilderFill(Day, "Y", 1, 25m, 1m);
        var left = Run([new(Day, 98)], [x, y], 2m);
        var reordered = Run([new(Day, 98)], [y, x], 2m);
        var right = Run([new(Day, 97)], [y, x, x], 3m);

        StrategyBuilderProviderImpact.Measure(left, reordered, default).NeedsReview.Should().BeFalse();
        var result = StrategyBuilderProviderImpact.Measure(left, right, default);
        result.DifferentFillDates.Should().Be(1);
        result.FirstFillDifference.Should().Be(Day);
        result.CommissionDifference.Should().Be(1m);
        result.BeforeCommissionDifference.Should().Be(0m, "net P&L already includes the extra unit of fees");
        result.LastShared!.Difference.Should().Be(-1m);
    }

    [Fact]
    public void Measure_SameNetAndFillCountButDifferentPrices_DetectsOffsettingExecutionDifferences()
    {
        var x = new StrategyBuilderFill(Day, "X", 1, 100m, 0m);
        var sell = x with { Date = Day.AddDays(1), Quantity = -1, Price = 101m };
        var left = Run([new(Day, 100), new(sell.Date, 101)], [x, sell]);
        var right = left with { Fills = [x with { Price = 99m }, sell with { Price = 100m }] };

        var result = StrategyBuilderProviderImpact.Measure(left, right, default);
        result.DifferentDates.Should().Be(0);
        result.DifferentFillDates.Should().Be(2);
        result.NeedsReview.Should().BeTrue();
    }

    [Fact]
    public void Measure_UnlistedFillsOrMissingEquity_DoesNotReportAgreement()
    {
        var first = Run([new(Day, 100)]);
        var truncated = first with { Summary = first.Summary! with { FillCount = 5_001 } };
        foreach (var run in new[] { truncated, first with { Fills = null } })
        {
            var result = StrategyBuilderProviderImpact.Measure(first, run, default);
            result.DifferentFillDates.Should().BeNull();
            result.FirstFillDifference.Should().BeNull();
            result.Incomplete.Should().BeTrue();
            result.NeedsReview.Should().BeTrue();
        }

        var missing = StrategyBuilderProviderImpact.Measure(first, first with { Equity = null }, default);
        missing.SecondMaxDrawdown.Should().BeNull();
        missing.LastShared.Should().BeNull();
        missing.DifferentFillDates.Should().Be(0);
        missing.NeedsReview.Should().BeTrue();
    }

    [Fact]
    public void Measure_Cancelled_StopsBeforeReturningAPartialComparison()
    {
        var first = Run([new(Day, 100)]);
        var act = () => StrategyBuilderProviderImpact.Measure(first, first, new CancellationToken(true));
        act.Should().Throw<OperationCanceledException>();
    }

    private static StrategyBuilderBacktestResponse Run(
        StrategyBuilderEquityPoint[] points, StrategyBuilderFill[]? fills = null, decimal fees = 0m) =>
        new(new StrategyBuilderValidation(true, []),
            new(100, points[^1].Equity, points[^1].Equity - 100m, 0, 0, null, 0, 0, null, fees, 0, fills?.Length ?? 0, points.Length),
            Equity: points, Fills: fills ?? [],
            Daily: new([.. points.Select(p => p.Date)], new Dictionary<string, IReadOnlyList<double?>>(),
                new Dictionary<string, IReadOnlyList<decimal?>> { ["X"] = [.. points.Select(_ => (decimal?)100m)] }));
}
