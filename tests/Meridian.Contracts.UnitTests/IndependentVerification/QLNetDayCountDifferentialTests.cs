using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using QLNet;

namespace Meridian.Contracts.UnitTests.IndependentVerification;

/// <summary>
/// Differential conformance of <see cref="DayCountConventions"/>, Meridian's single canonical
/// day-count engine, against independently implemented QLNet day counters. Each Meridian convention
/// is paired only with the QLNet counter whose published definition is the same ISDA 2006 rule; a
/// convention without an equivalent is not compared. Seeded date pairs plus an explicit month-end,
/// February and leap-year edge grid make every discrepancy reproducible.
/// </summary>
public sealed class QLNetDayCountDifferentialTests
{
    private const int Seed = 20261207;
    private const int PairsPerConvention = 3000;
    private const double Tolerance = 1e-12;

    public static IEnumerable<object[]> EquivalentConventions() =>
    [
        [DayCountConvention.Actual360],
        [DayCountConvention.Actual365],
        [DayCountConvention.Actual36525],
        [DayCountConvention.Nl365],
        [DayCountConvention.Thirty360],
        [DayCountConvention.ThirtyE360],
        [DayCountConvention.ActualActualIsda],
    ];

    [Theory]
    [MemberData(nameof(EquivalentConventions))]
    public void Year_fraction_agrees_with_QLNet_on_seeded_and_edge_dates(DayCountConvention convention)
    {
        var reference = Counter(convention);
        var failures = new List<string>();
        foreach (var (start, end) in DatePairs(Seed + (int)convention))
        {
            var meridian = (double)DayCountConventions.Fraction(convention, start, end);
            var expected = reference.yearFraction(QLNetReference.ToQl(start), QLNetReference.ToQl(end));
            if (!(Math.Abs(meridian - expected) <= Tolerance))
                failures.Add($"{convention} {start:yyyy-MM-dd}->{end:yyyy-MM-dd}: Meridian={meridian:R} QLNet={expected:R} ({reference.name()})");
        }

        failures.Should().BeEmpty("Meridian {0} must match {1} {2}", convention, QLNetReference.Engine, reference.name());
    }

    [Fact]
    public void Thirty_E_360_ISDA_agrees_with_QLNet_German_including_the_February_maturity_carve_out()
    {
        var failures = new List<string>();
        foreach (var (start, end) in DatePairs(Seed + 100))
        {
            // The period ends at maturity half of the time so the §4.16(h) termination carve-out is exercised.
            var maturity = end.Day % 2 == 0 ? end : end.AddYears(1);
            var reference = new Thirty360(Thirty360.Thirty360Convention.German, QLNetReference.ToQl(maturity));
            var context = new DayCountPeriodContext([], null, maturity);
            DayCountConventions.TryFraction(DayCountConvention.ThirtyE360Isda, start, end, context, out var fraction, out var refusal)
                .Should().BeTrue(refusal);
            var expected = reference.yearFraction(QLNetReference.ToQl(start), QLNetReference.ToQl(end));
            if (!(Math.Abs((double)fraction - expected) <= Tolerance))
                failures.Add($"30E/360 ISDA {start:yyyy-MM-dd}->{end:yyyy-MM-dd} maturity={maturity:yyyy-MM-dd}: Meridian={fraction} QLNet={expected:R}");
        }

        failures.Should().BeEmpty();
    }

    [Fact]
    public void Actual_Actual_ICMA_agrees_with_QLNet_ISMA_inside_regular_coupon_periods()
    {
        var rng = new Random(Seed + 200);
        var reference = new ActualActual(ActualActual.Convention.ISMA);
        var failures = new List<string>();
        foreach (var couponsPerYear in new[] { 1, 2, 4, 12 })
        {
            for (var i = 0; i < 500; i++)
            {
                var periodStart = new DateOnly(1995, 1, 1).AddDays(rng.Next(0, 365 * 60));
                var periodEnd = periodStart.AddMonths(12 / couponsPerYear);
                var length = periodEnd.DayNumber - periodStart.DayNumber;
                var start = periodStart.AddDays(rng.Next(0, length));
                var end = start.AddDays(rng.Next(1, periodEnd.DayNumber - start.DayNumber + 1));
                var meridian = (double)DayCountConventions.ActualActualIcmaFraction(start, end, periodStart, periodEnd, couponsPerYear);
                var expected = reference.yearFraction(QLNetReference.ToQl(start), QLNetReference.ToQl(end),
                    QLNetReference.ToQl(periodStart), QLNetReference.ToQl(periodEnd));
                if (!(Math.Abs(meridian - expected) <= Tolerance))
                    failures.Add($"ICMA f={couponsPerYear} [{periodStart:yyyy-MM-dd},{periodEnd:yyyy-MM-dd}) {start:yyyy-MM-dd}->{end:yyyy-MM-dd}: Meridian={meridian:R} QLNet={expected:R}");
            }
        }

        failures.Should().BeEmpty();
    }

    [Fact]
    public void Business_252_agrees_with_QLNet_when_both_use_the_same_Brazil_calendar()
    {
        // Meridian owns its calendars; this check isolates the counting rule by feeding Meridian QLNet's
        // Brazil settlement calendar, so any disagreement is a counting-convention defect, not holidays.
        var brazil = new Brazil(Brazil.Market.Settlement);
        var reference = new Business252(brazil);
        bool IsBusinessDay(DateOnly date) => brazil.isBusinessDay(QLNetReference.ToQl(date));
        var failures = new List<string>();
        foreach (var (start, end) in DatePairs(Seed + 300).Take(400))
        {
            var meridian = (double)DayCountConventions.Fraction(DayCountConvention.Business252, start, end, IsBusinessDay);
            var expected = reference.yearFraction(QLNetReference.ToQl(start), QLNetReference.ToQl(end));
            if (!(Math.Abs(meridian - expected) <= Tolerance))
                failures.Add($"BUS/252 {start:yyyy-MM-dd}->{end:yyyy-MM-dd}: Meridian={meridian:R} QLNet={expected:R}");
        }

        failures.Should().BeEmpty();
    }

    [Fact]
    public void Differential_check_detects_a_seeded_convention_substitution()
    {
        // Mutation evidence: a 30/360 US engine silently standing in for 30E/360 must be detected.
        var reference = Counter(DayCountConvention.ThirtyE360);
        var detected = DatePairs(Seed + 400).Count(pair =>
            Math.Abs((double)DayCountConventions.Fraction(DayCountConvention.Thirty360, pair.Start, pair.End)
                - reference.yearFraction(QLNetReference.ToQl(pair.Start), QLNetReference.ToQl(pair.End))) > Tolerance);
        detected.Should().BePositive();
    }

    private static DayCounter Counter(DayCountConvention convention) => convention switch
    {
        DayCountConvention.Actual360 => new Actual360(),
        DayCountConvention.Actual365 => new Actual365Fixed(),
        DayCountConvention.Actual36525 => new Actual36525(),
        DayCountConvention.Nl365 => new Actual365Fixed(Actual365Fixed.Convention.NoLeap),
        DayCountConvention.Thirty360 => new Thirty360(Thirty360.Thirty360Convention.BondBasis),
        DayCountConvention.ThirtyE360 => new Thirty360(Thirty360.Thirty360Convention.European),
        DayCountConvention.ActualActualIsda => new ActualActual(ActualActual.Convention.ISDA),
        _ => throw new ArgumentOutOfRangeException(nameof(convention), convention, "No definitionally equivalent QLNet day counter.")
    };

    internal static IEnumerable<(DateOnly Start, DateOnly End)> DatePairs(int seed)
    {
        // Edge grid: every month-end, the 30th, February 28/29 and the 1st across leap and non-leap years.
        var anchors = new List<DateOnly>();
        foreach (var year in new[] { 1999, 2000, 2023, 2024, 2100 })
            for (var month = 1; month <= 12; month++)
            {
                var last = DateTime.DaysInMonth(year, month);
                anchors.Add(new DateOnly(year, month, 1));
                anchors.Add(new DateOnly(year, month, last));
                if (last >= 30)
                    anchors.Add(new DateOnly(year, month, 30));
                if (month == 2)
                    anchors.Add(new DateOnly(year, 2, 28));
            }

        var rng = new Random(seed);
        for (var i = 0; i < 400; i++)
        {
            var start = anchors[rng.Next(anchors.Count)];
            var end = anchors[rng.Next(anchors.Count)];
            if (end > start)
                yield return (start, end);
        }

        for (var i = 0; i < PairsPerConvention; i++)
        {
            var start = new DateOnly(1990, 1, 1).AddDays(rng.Next(0, 365 * 70));
            yield return (start, start.AddDays(rng.Next(1, 4000)));
        }
    }
}
