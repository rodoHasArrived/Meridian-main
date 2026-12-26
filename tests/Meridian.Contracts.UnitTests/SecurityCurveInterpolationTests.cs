using FluentAssertions;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Preserves dated financial values while removing repeated curve sorting. Hand-worked cases
/// establish financial expectations; the frozen baseline additionally protects raw DTO behavior,
/// including inputs that publication validation would reject. No retained curve is modified.
/// </summary>
public sealed class SecurityCurveInterpolationTests
{
    private static readonly DateOnly AsOf = new(2026, 1, 1);
    private static readonly Guid CurveId = Guid.Parse("af56bb04-ff7a-4b2b-91c4-21217c104601");
    private static readonly Guid VersionId = Guid.Parse("af56bb04-ff7a-4b2b-91c4-21217c104602");

    [Fact]
    public void ValueAt_DiscountWithoutAsOfPillar_InterpolatesFromOneAndRefusesExtrapolation()
    {
        // Ten-day discount steps of 0.10: halfway to each pillar is 0.95 and 0.85.
        var curve = Curve([Point(20, 0.80m), Point(10, 0.90m)]);

        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(-1)).Should().Be(1m);
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(0)).Should().Be(1m);
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(5)).Should().Be(0.95m);
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(10)).Should().Be(0.90m);
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(15)).Should().Be(0.85m);
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(20)).Should().Be(0.80m);
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(21)).Should().BeNull();
    }

    [Theory]
    [InlineData(SecurityCurveKind.Forward)]
    [InlineData(SecurityCurveKind.Inflation)]
    [InlineData((SecurityCurveKind)99)]
    public void ValueAt_NonDiscountKind_HoldsEndpointsAndInterpolatesByCalendarDay(SecurityCurveKind kind)
    {
        var curve = Curve([Point(20, 0.06m), Point(10, 0.04m)]);

        SecurityCurveRules.ValueAt(curve, kind, Day(-1)).Should().Be(0.04m);
        SecurityCurveRules.ValueAt(curve, kind, Day(10)).Should().Be(0.04m);
        SecurityCurveRules.ValueAt(curve, kind, Day(15)).Should().Be(0.05m);
        SecurityCurveRules.ValueAt(curve, kind, Day(20)).Should().Be(0.06m);
        SecurityCurveRules.ValueAt(curve, kind, Day(21)).Should().Be(0.06m);
    }

    [Theory]
    [InlineData(SecurityCurveKind.Discount)]
    [InlineData(SecurityCurveKind.Forward)]
    [InlineData(SecurityCurveKind.Inflation)]
    public void ValueAt_EmptyOrNullPoints_RemainsUnavailable(SecurityCurveKind kind)
    {
        SecurityCurveRules.ValueAt(Curve([]), kind, Day(0)).Should().BeNull();
        SecurityCurveRules.ValueAt(Curve(null!), kind, Day(0)).Should().BeNull();
    }

    [Fact]
    public void ValueAt_SinglePillar_PreservesLeadInExactPointAndEndBehavior()
    {
        var curve = Curve([Point(10, 0.90m)]);

        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(5)).Should().Be(0.95m);
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(10)).Should().Be(0.90m);
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(11)).Should().BeNull();
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Forward, Day(5)).Should().Be(0.90m);
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Forward, Day(11)).Should().Be(0.90m);
    }

    [Theory]
    [InlineData(SecurityCurveKind.Discount)]
    [InlineData(SecurityCurveKind.Forward)]
    [InlineData(SecurityCurveKind.Inflation)]
    public void ValueAt_UnsortedDuplicateDates_PreservesStableFirstRightAndLastLeft(SecurityCurveKind kind)
    {
        SecurityCurvePointDto[] points =
        [Point(20, 0.80m), Point(10, 0.90m), Point(30, 0.60m), Point(10, 0.85m), Point(20, 0.70m), Point(30, 0.50m)];
        var originalOrder = points.ToArray();
        var curve = Curve(points);

        // Stable sorting uses the first duplicate at an exact date and the last duplicate
        // on the left of the next interval: (0.85 + 0.80)/2 and (0.70 + 0.60)/2.
        SecurityCurveRules.ValueAt(curve, kind, Day(10)).Should().Be(0.90m);
        SecurityCurveRules.ValueAt(curve, kind, Day(15)).Should().Be(0.825m);
        SecurityCurveRules.ValueAt(curve, kind, Day(20)).Should().Be(0.80m);
        SecurityCurveRules.ValueAt(curve, kind, Day(25)).Should().Be(0.65m);
        SecurityCurveRules.ValueAt(curve, kind, Day(30)).Should().Be(0.60m);
        SecurityCurveRules.ValueAt(curve, kind, Day(31)).Should().Be(kind == SecurityCurveKind.Discount ? null : 0.50m);
        points.Should().Equal(originalOrder, "lookup must not sort caller-owned points in place");
    }

    [Fact]
    public void ValueAt_AllPillarsOnOneDate_UsesFirstAtDateAndLastAfterIt()
    {
        var curve = Curve([Point(10, 0.90m), Point(10, 0.70m), Point(10, 0.80m)]);

        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(5)).Should().Be(0.95m);
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Forward, Day(10)).Should().Be(0.90m);
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Forward, Day(11)).Should().Be(0.80m);
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(11)).Should().BeNull();
    }

    [Fact]
    public void ValueAt_SignedRates_PreservesFactorsAboveOneAndNegativeForwardRates()
    {
        var discount = Curve([Point(0, 1m), Point(10, 1.02m), Point(20, 1.04m)]);
        SecurityCurveRules.ValueAt(discount, SecurityCurveKind.Discount, Day(5)).Should().Be(1.01m);
        SecurityCurveRules.ValueAt(discount, SecurityCurveKind.Discount, Day(15)).Should().Be(1.03m);
        SecurityCurveRules.DiscountFactorAt(discount, Day(10), Day(20)).Should().Be(52m / 51m);

        var forward = Curve([Point(0, -0.02m), Point(20, 0.02m)]);
        SecurityCurveRules.ValueAt(forward, SecurityCurveKind.Forward, Day(-1)).Should().Be(-0.02m);
        SecurityCurveRules.ValueAt(forward, SecurityCurveKind.Forward, Day(5)).Should().Be(-0.01m);
        SecurityCurveRules.ValueAt(forward, SecurityCurveKind.Forward, Day(10)).Should().Be(0m);
    }

    [Fact]
    public void DiscountFactorAt_ValuationBetweenPillars_RebasesWithoutChangingDecimalPrecision()
    {
        var curve = Curve([Point(20, 0.60m), Point(0, 1m), Point(10, 0.80m)]);

        // Day 10 to day 20: 0.60/0.80. Day 5 to day 15: 0.70/0.90.
        SecurityCurveRules.DiscountFactorAt(curve, Day(10), Day(20)).Should().Be(0.75m);
        SecurityCurveRules.DiscountFactorAt(curve, Day(5), Day(15)).Should().Be(7m / 9m);
        SecurityCurveRules.DiscountFactorAt(curve, Day(5), Day(21)).Should().BeNull();
        SecurityCurveRules.DiscountFactorAt(curve, Day(5), Day(5)).Should().Be(1m);
        SecurityCurveRules.DiscountFactorAt(curve, Day(5), Day(4)).Should().Be(1m);
    }

    [Fact]
    public void DiscountFactorAt_ZeroPaymentFactorAndMissingCoverage_RemainDistinct()
    {
        // Zero is raw DTO compatibility, not permission to publish a zero discount factor.
        var curve = Curve([Point(0, 1m), Point(10, 0m)]);

        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(10)).Should().Be(0m);
        SecurityCurveRules.DiscountFactorAt(curve, Day(0), Day(10)).Should().Be(0m);
        SecurityCurveRules.DiscountFactorAt(curve, Day(0), Day(11)).Should().BeNull();
        SecurityCurveRules.DiscountFactorAt(Curve([]), Day(0), Day(10)).Should().BeNull();
        SecurityCurveRules.DiscountFactorAt(Curve(null!), Day(0), Day(10)).Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void DiscountFactorAt_NonpositiveValuationFactor_RemainsUnavailable(int factor)
    {
        var curve = Curve([Point(0, factor), Point(10, 0.90m)]);

        SecurityCurveRules.DiscountFactorAt(curve, Day(0), Day(10)).Should().BeNull();
    }

    [Fact]
    public void ValueAt_CallerChangesPointsBetweenCalls_ObservesTheChangedValuesAndOrder()
    {
        var points = new List<SecurityCurvePointDto> { Point(20, 0.80m), Point(0, 1m) };
        var curve = Curve(points);

        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(10)).Should().Be(0.90m);
        points[0] = Point(20, 0.60m);
        points.Reverse();
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(10)).Should().Be(0.80m);
        points.Clear();
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(10)).Should().BeNull();
    }

    [Fact]
    public async Task ValueAt_ParallelVersionsSharingIdentity_DoNotShareFinancialValues()
    {
        var tasks = Enumerable.Range(0, 8).Select(index => Task.Run(() =>
        {
            // Deliberately shared IDs and distinct point populations expose accidental ID caches.
            var curve = Curve([Point(20, 0.20m + index * 0.10m), Point(0, 1m)]) with { Version = index + 1 };
            var sum = 0m;
            for (var call = 0; call < 500; call++)
                sum += SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(10))!.Value;
            return (Actual: sum, Expected: 500m * (0.60m + index * 0.05m));
        })).ToArray();

        var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));

        foreach (var result in results)
            result.Actual.Should().Be(result.Expected);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(20)]
    public void ValueAt_NullPointAnywhere_PreservesFailureBeforeReturningABoundary(int day)
    {
        var curve = Curve([Point(0, 1m), Point(10, 0.90m), null!]);

        Action baseline = () => FrozenSortedValueAt(curve, SecurityCurveKind.Discount, Day(day));
        Action actual = () => SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, Day(day));

        baseline.Should().Throw<NullReferenceException>();
        actual.Should().Throw<NullReferenceException>();
    }

    [Fact]
    public void DiscountFactorAt_AlreadyDuePayment_DoesNotRequireAnyCurvePoints()
    {
        SecurityCurveRules.DiscountFactorAt(Curve([null!]), Day(0), Day(0)).Should().Be(1m);
        SecurityCurveRules.DiscountFactorAt(Curve([]), Day(0), Day(-1)).Should().Be(1m);
    }

    [Fact]
    public void CurveLookup_NullVersion_PreservesArgumentValidation()
    {
        Action value = () => SecurityCurveRules.ValueAt(null!, SecurityCurveKind.Discount, Day(0));
        Action discount = () => SecurityCurveRules.DiscountFactorAt(null!, Day(0), Day(0));

        value.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("version");
        discount.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("discount");
    }

    [Theory]
    [InlineData(15)]
    [InlineData(20)]
    public void ValueAt_OverflowingDifferenceIncludingExactRightPillar_PreservesDecimalFailure(int day)
    {
        var curve = Curve([Point(10, decimal.MinValue), Point(20, decimal.MaxValue)]);

        // The baseline subtracts right-left even at weight 1. Returning the exact right
        // point directly would change this raw-input failure into a reported value.
        Action baseline = () => FrozenSortedValueAt(curve, SecurityCurveKind.Forward, Day(day));
        Action actual = () => SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Forward, Day(day));

        baseline.Should().Throw<OverflowException>();
        actual.Should().Throw<OverflowException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ValueAt_ExactPillarWithLargeSameSignValues_PreservesCancellationRounding(bool negative)
    {
        var sign = negative ? -1m : 1m;
        var curve = Curve([Point(10, sign * decimal.MaxValue), Point(20, sign * 0.0100000000000000000000000000m)]);

        // At this magnitude decimal cannot retain the hundredth in right-left. The
        // original subtraction/addition returns zero, even at the exact right pillar.
        var expected = FrozenSortedValueAt(curve, SecurityCurveKind.Inflation, Day(20));
        var actual = SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Inflation, Day(20));

        expected.Should().Be(0m);
        actual.Should().Be(0m);
        decimal.GetBits(actual!.Value).Should().Equal(decimal.GetBits(expected!.Value));
    }

    [Fact]
    public void ValueAt_SmallSignedHighScaleRates_PreservesAllDecimalDigits()
    {
        var curve = Curve([Point(10, -0.0000000000000000000000000001m), Point(20, -0.0000000000000000000000000003m)]);

        var actual = SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Forward, Day(15));

        actual.Should().Be(-0.0000000000000000000000000002m);
        decimal.GetBits(actual!.Value).Should().Equal(decimal.GetBits(-0.0000000000000000000000000002m));
    }

    [Fact]
    public void ValueAt_DateRangeExtremes_PreservesEndpointAndInteriorArithmetic()
    {
        var curve = Curve([new(DateOnly.MaxValue, 0.80m), new(DateOnly.MinValue, 1m)]) with { AsOf = DateOnly.MinValue };
        var middle = DateOnly.FromDayNumber(DateOnly.MaxValue.DayNumber / 2);
        var expected = 1m - 0.20m * ((decimal)middle.DayNumber / DateOnly.MaxValue.DayNumber);

        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, DateOnly.MinValue).Should().Be(1m);
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, middle).Should().Be(expected);
        SecurityCurveRules.ValueAt(curve, SecurityCurveKind.Discount, DateOnly.MaxValue).Should().Be(0.80m);
    }

    [Fact]
    public void ValueAt_SeededRawPointPopulations_MatchesFrozenSortedBaselineExactly()
    {
        var random = new Random(40217);
        SecurityCurveKind[] kinds = [SecurityCurveKind.Discount, SecurityCurveKind.Forward, SecurityCurveKind.Inflation, (SecurityCurveKind)99];
        for (var sample = 0; sample < 64; sample++)
        {
            var points = Enumerable.Range(0, random.Next(0, 25))
                .Select(_ => Point(random.Next(-5, 31), random.Next(-50, 151) / 100m)).ToArray();
            var curve = Curve(points);
            foreach (var kind in kinds)
            {
                for (var day = -7; day <= 32; day++)
                {
                    var expected = FrozenSortedValueAt(curve, kind, Day(day));
                    var actual = SecurityCurveRules.ValueAt(curve, kind, Day(day));
                    actual.Should().Be(expected,
                        "raw sample {0}, kind {1}, day {2} must preserve exact decimal behavior", sample, kind, day);
                    if (expected is { } value)
                        decimal.GetBits(actual!.Value).Should().Equal(decimal.GetBits(value),
                            "scale and sign must also agree for raw sample {0}, kind {1}, day {2}", sample, kind, day);
                }
            }
        }
    }

    [Fact]
    public void DiscountFactorAt_RepeatedLookups_DoNotAllocatePerPayment()
    {
        var curve = Curve([Point(20, 0.80m), Point(0, 1m), Point(10, 0.90m)]);
        var dates = Enumerable.Range(1, 19).Select(Day).ToArray();
        var valuationDate = Day(0);
        for (var call = 0; call < 2048; call++)
            _ = SecurityCurveRules.DiscountFactorAt(curve, valuationDate, dates[call % dates.Length]);

        const int calls = 4096;
        var expected = 0m;
        for (var call = 0; call < calls; call++)
            expected += 1m - (call % dates.Length + 1) / 100m;

        var sum = 0m;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var call = 0; call < calls; call++)
            sum += SecurityCurveRules.DiscountFactorAt(curve, valuationDate, dates[call % dates.Length])!.Value;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        sum.Should().Be(expected);
        allocated.Should().Be(0, "repeated financial lookups must not recreate sorted arrays or enumerators for every payment");
    }

    private static DateOnly Day(int offset) => AsOf.AddDays(offset);
    private static SecurityCurvePointDto Point(int day, decimal value) => new(Day(day), value);
    private static SecurityCurveVersionDto Curve(IReadOnlyList<SecurityCurvePointDto> points) =>
        new(VersionId, CurveId, "SYNTHETIC-CURVE", 1, AsOf, DateTimeOffset.UnixEpoch, null,
            "synthetic", "test", points, new string('a', 64));

    // Frozen characterization oracle from 7760d0cbee597a4528cc563332a8017d71e6487e.
    // This supplements the independent examples above; it is not their financial oracle.
    private static decimal? FrozenSortedValueAt(SecurityCurveVersionDto version, SecurityCurveKind kind, DateOnly date)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (version.Points is not { Count: > 0 })
            return null;

        var ordered = version.Points.OrderBy(static point => point.Date).ToArray();
        if (kind == SecurityCurveKind.Discount && date < ordered[0].Date)
        {
            if (date <= version.AsOf)
                return 1m;
            var lead = ordered[0].Date.DayNumber - version.AsOf.DayNumber;
            var along = (decimal)(date.DayNumber - version.AsOf.DayNumber) / lead;
            return 1m + ((ordered[0].Value - 1m) * along);
        }
        if (date <= ordered[0].Date)
            return ordered[0].Value;
        for (var i = 1; i < ordered.Length; i++)
        {
            var right = ordered[i];
            if (date > right.Date)
                continue;
            var left = ordered[i - 1];
            var span = right.Date.DayNumber - left.Date.DayNumber;
            if (span == 0)
                return right.Value;
            var weight = (decimal)(date.DayNumber - left.Date.DayNumber) / span;
            return left.Value + ((right.Value - left.Value) * weight);
        }
        return kind == SecurityCurveKind.Discount ? null : ordered[^1].Value;
    }
}
