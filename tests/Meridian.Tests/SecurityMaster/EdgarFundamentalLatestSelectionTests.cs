using FluentAssertions;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// <see cref="EdgarFundamentalSelection.SelectLatest"/>: the latest period of one shape reported
/// before a date, with the exact-period admission rules of <see cref="EdgarFundamentalSelection.Select"/>.
/// </summary>
public sealed class EdgarFundamentalLatestSelectionTests
{
    private const string Cik = "0000000201";
    private const string Digest = "abcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcd";

    private static (EdgarXbrlFact Fact, EdgarFilingSummary Filing) Fact(
        decimal? value, DateOnly? start, DateOnly end, string accession, DateOnly filed, string form = "10-K", bool evidence = true)
    {
        var fact = new EdgarXbrlFact(Cik, "us-gaap", "Revenues", "USD", value, null, start, end, end.Year, "FY", form, accession, filed, null)
        {
            SourceSha256 = evidence ? Digest : null,
            SourceLocation = "companyfacts"
        };
        var filing = new EdgarFilingSummary(Cik, accession, form, filed, end, null, null, null, null, null, null, true, true, [])
        {
            SourceSha256 = Digest,
            SourceLocation = "submissions"
        };
        return (fact, filing);
    }

    private static EdgarResearchDataset Dataset(params (EdgarXbrlFact Fact, EdgarFilingSummary Filing)[] items) =>
        new("dataset-1",
            new EdgarFilerRecord(Cik, "Filer", null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null,
                [], [], [], [], [.. items.Select(i => i.Filing).DistinctBy(f => f.AccessionNumber)], DateTimeOffset.UnixEpoch)
            {
                HistoricalFilesComplete = true,
                SourceSha256 = Digest
            },
            [.. items.Select(i => i.Fact)], DateTimeOffset.UnixEpoch);

    [Fact]
    public void SelectLatest_ReadsTheLatestAnnualPeriod_AndIgnoresQuarterlyDurationsInTheSameFiling()
    {
        var dataset = Dataset(
            Fact(900m, new(2014, 1, 1), new(2014, 12, 31), "0000000201-15-000001", new(2015, 2, 1)),
            Fact(1_000m, new(2015, 1, 1), new(2015, 12, 31), "0000000201-16-000001", new(2016, 2, 1)),
            Fact(260m, new(2015, 10, 1), new(2015, 12, 31), "0000000201-16-000001", new(2016, 2, 1)));

        var annual = EdgarFundamentalSelection.SelectLatest(dataset, "us-gaap", "Revenues", "USD", EdgarReportingPeriod.Annual, new(2016, 3, 1));
        var quarterly = EdgarFundamentalSelection.SelectLatest(dataset, "us-gaap", "Revenues", "USD", EdgarReportingPeriod.Quarterly, new(2016, 3, 1));

        annual.Status.Should().Be(EdgarFundamentalStatus.Available);
        annual.Fact!.NumericValue.Should().Be(1_000m);
        quarterly.Fact!.NumericValue.Should().Be(260m);
    }

    [Fact]
    public void SelectLatest_WhenTheLatestPeriodLacksEvidence_ReportsItInsteadOfFallingBackToAnEarlierPeriod()
    {
        var dataset = Dataset(
            Fact(900m, new(2014, 1, 1), new(2014, 12, 31), "0000000201-15-000001", new(2015, 2, 1)),
            Fact(1_000m, new(2015, 1, 1), new(2015, 12, 31), "0000000201-16-000001", new(2016, 2, 1), evidence: false));

        var result = EdgarFundamentalSelection.SelectLatest(dataset, "us-gaap", "Revenues", "USD", EdgarReportingPeriod.Annual, new(2016, 3, 1));

        result.Status.Should().Be(EdgarFundamentalStatus.IncompleteCoverage);
        result.Fact.Should().BeNull();
    }

    [Fact]
    public void SelectLatest_WithNothingFiledBeforeTheDate_AndUnverifiedCoverage_SaysWhich()
    {
        var dataset = Dataset(Fact(1_000m, new(2015, 1, 1), new(2015, 12, 31), "0000000201-16-000001", new(2016, 2, 1)));

        EdgarFundamentalSelection.SelectLatest(dataset, "us-gaap", "Revenues", "USD", EdgarReportingPeriod.Annual, new(2016, 2, 1))
            .Status.Should().Be(EdgarFundamentalStatus.NoAdmissibleFiling, "a filing counts only from the day after it was filed");
        EdgarFundamentalSelection.SelectLatest(dataset, "us-gaap", "Revenues", "EUR", EdgarReportingPeriod.Annual, new(2016, 3, 1))
            .Status.Should().Be(EdgarFundamentalStatus.NoAdmissibleFiling, "no unit is converted");
        EdgarFundamentalSelection.SelectLatest(dataset with { Filer = dataset.Filer with { HistoricalFilesComplete = false } },
                "us-gaap", "Revenues", "USD", EdgarReportingPeriod.Annual, new(2016, 3, 1))
            .Status.Should().Be(EdgarFundamentalStatus.IncompleteCoverage);
    }

    [Fact]
    public void SelectLatest_WithTwoAnnualPeriodsEndingTheSameDay_IsConflicting()
    {
        var dataset = Dataset(
            Fact(1_000m, new(2015, 1, 1), new(2015, 12, 31), "0000000201-16-000001", new(2016, 2, 1)),
            Fact(1_010m, new(2014, 12, 28), new(2015, 12, 31), "0000000201-16-000001", new(2016, 2, 1)));

        EdgarFundamentalSelection.SelectLatest(dataset, "us-gaap", "Revenues", "USD", EdgarReportingPeriod.Annual, new(2016, 3, 1))
            .Status.Should().Be(EdgarFundamentalStatus.ConflictingEvidence);
    }

    [Fact]
    public void SelectYearEarlier_ReadsThePriorYearAsMostRecentlyFiled_AcrossA53WeekYear()
    {
        // FY2015 is a 53-week year (371 days) after a 52-week FY2014, restated from 900 to 880 in the FY2015 10-K.
        var dataset = Dataset(
            Fact(700m, new(2013, 1, 1), new(2013, 12, 28), "0000000201-14-000001", new(2014, 2, 1)),
            Fact(900m, new(2013, 12, 29), new(2014, 12, 27), "0000000201-15-000001", new(2015, 2, 1)),
            Fact(880m, new(2013, 12, 29), new(2014, 12, 27), "0000000201-16-000001", new(2016, 2, 1)),
            Fact(1_000m, new(2014, 12, 28), new(2016, 1, 2), "0000000201-16-000001", new(2016, 2, 1)));
        var latest = EdgarFundamentalSelection.SelectLatest(dataset, "us-gaap", "Revenues", "USD", EdgarReportingPeriod.Annual, new(2016, 3, 1));

        var earlier = EdgarFundamentalSelection.SelectYearEarlier(dataset, latest, EdgarReportingPeriod.Annual);

        latest.Fact!.NumericValue.Should().Be(1_000m);
        earlier.Status.Should().Be(EdgarFundamentalStatus.Available);
        earlier.Fact!.NumericValue.Should().Be(880m);
        earlier.Request.EndDate.Should().Be(new DateOnly(2014, 12, 27));
    }

    [Fact]
    public void SelectYearEarlier_NeverSkipsAMissingYear_NorGuessesBetweenTwoPeriods()
    {
        var skipped = Dataset(
            Fact(700m, new(2013, 1, 1), new(2013, 12, 31), "0000000201-14-000001", new(2014, 2, 1)),
            Fact(1_000m, new(2015, 1, 1), new(2015, 12, 31), "0000000201-16-000001", new(2016, 2, 1)));
        var ambiguous = Dataset(
            Fact(900m, new(2014, 1, 1), new(2014, 12, 31), "0000000201-15-000001", new(2015, 2, 1)),
            Fact(890m, new(2013, 12, 28), new(2014, 12, 26), "0000000201-15-000001", new(2015, 2, 1)),
            Fact(1_000m, new(2015, 1, 1), new(2015, 12, 31), "0000000201-16-000001", new(2016, 2, 1)));

        YearEarlier(skipped).Status.Should().Be(EdgarFundamentalStatus.NoAdmissibleFiling);
        YearEarlier(ambiguous).Status.Should().Be(EdgarFundamentalStatus.ConflictingEvidence);

        static EdgarFundamentalObservation YearEarlier(EdgarResearchDataset dataset) =>
            EdgarFundamentalSelection.SelectYearEarlier(dataset,
                EdgarFundamentalSelection.SelectLatest(dataset, "us-gaap", "Revenues", "USD", EdgarReportingPeriod.Annual, new(2016, 3, 1)),
                EdgarReportingPeriod.Annual);
    }

    [Theory]
    [InlineData(null, "2015-12-31", EdgarReportingPeriod.Instant, true)]
    [InlineData("2015-01-01", "2015-12-31", EdgarReportingPeriod.Instant, false)]
    [InlineData("2014-12-28", "2015-12-26", EdgarReportingPeriod.Annual, true)] // 52-week year
    [InlineData("2015-07-01", "2015-12-31", EdgarReportingPeriod.Annual, false)] // half year
    [InlineData("2015-10-01", "2015-12-31", EdgarReportingPeriod.Quarterly, true)]
    public void HasShape_RecognisesPeriodShapes(string? start, string end, EdgarReportingPeriod period, bool expected) =>
        EdgarFundamentalSelection.HasShape(start is null ? null : DateOnly.Parse(start), DateOnly.Parse(end), period).Should().Be(expected);
}
