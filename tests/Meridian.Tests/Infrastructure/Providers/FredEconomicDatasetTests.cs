using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.ReferenceRates;
using Meridian.Infrastructure.Adapters.Fred;
using Meridian.Tests.TestHelpers;

namespace Meridian.Tests.Infrastructure.Providers;

[Trait("Category", "Unit")]
public sealed class FredEconomicDatasetTests
{
    private static readonly DateOnly From = new(2020, 1, 1);
    private static readonly DateOnly Through = new(2020, 1, 31);
    private static readonly DateOnly Cutoff = new(2020, 2, 28);
    private static readonly DateOnly Earliest = new(1776, 7, 4);
    private static readonly TimeProvider Clock = new FixedClock();

    [Fact]
    public async Task AllVintages_PreservesRevisionsAcrossPagesAndAdmitsOnlyEligibleInformation()
    {
        using var handler = new StubHttpMessageHandler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/series", StringComparison.Ordinal))
                return Json(Metadata(Earliest, Cutoff));
            uri.Query.Should().Contain("output_type=1");
            return Json(uri.Query.Contains("offset=0", StringComparison.Ordinal)
                ? Page(Earliest, Cutoff, 1, 3, 0, 2, Row("2020-02-15", "2020-02-19", "5.5"), Row("2020-02-20", "2020-02-24", "4.0"))
                : Page(Earliest, Cutoff, 1, 3, 2, 2, Row("2020-02-25", "2020-02-28", "3.0")));
        });
        using var client = new HttpClient(handler);
        using var provider = new FredHistoricalDataProvider("synthetic-key", client);
        var dataset = await provider.GetEconomicDatasetAsync(new("UNRATE", From, Through,
            FredEconomicAcquisitionMode.AllVintages, Cutoff, PageSize: 2), Clock);
        dataset.Slices.Should().ContainSingle().Which.Observations.Select(row => row.Value).Should().Equal(5.5m, 4m, 3m);
        FredEconomicInformationAdmission.AtCompletedDate(dataset, new(2020, 2, 1), 90).Status.Should().Be(FredEconomicAdmissionStatus.Missing);
        FredEconomicInformationAdmission.AtCompletedDate(dataset, new(2020, 2, 15), 90).Observation!.Value.Should().Be(5.5m);
        FredEconomicInformationAdmission.AtCompletedDate(dataset, new(2020, 2, 20), 90).Observation!.Value.Should().Be(4m);
        FredEconomicInformationAdmission.AtCompletedDate(dataset, new(2020, 2, 25), 90).Observation!.Value.Should().Be(3m);
        FredEconomicInformationAdmission.AtDecision(dataset, new(2020, 2, 20, 16, 0, 0, TimeSpan.Zero), 90)
            .Observation!.Value.Should().Be(5.5m, "the revised vintage day is not yet completed");
        FredEconomicInformationAdmission.AtDecision(dataset, new(2020, 2, 21, 12, 0, 0, TimeSpan.Zero), 90)
            .Observation!.Value.Should().Be(4m);
        FredEconomicInformationAdmission.AtCompletedDate(dataset, new(2020, 2, 29), 90).Status.Should().Be(FredEconomicAdmissionStatus.NotCovered);
    }

    [Fact]
    public async Task InitialRelease_UsesNativeOutputFourAndCannotMasqueradeAsRevisedSnapshot()
    {
        using var handler = new StubHttpMessageHandler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/series", StringComparison.Ordinal))
                return Json(Metadata(Earliest, Cutoff));
            uri.Query.Should().Contain("output_type=4");
            return Json(Page(Earliest, Cutoff, 4, 1, 0, 2, Row("2020-02-15", "2020-02-19", "5.5")));
        });
        using var client = new HttpClient(handler);
        using var provider = new FredHistoricalDataProvider("synthetic-key", client);
        var dataset = await provider.GetEconomicDatasetAsync(new("UNRATE", From, Through,
            FredEconomicAcquisitionMode.InitialRelease, Cutoff, PageSize: 2), Clock);
        dataset.Slices.Single().Observations.Single().Value.Should().Be(5.5m);
        FredEconomicInformationAdmission.AtCompletedDate(dataset, Cutoff, 90).Status.Should().Be(FredEconomicAdmissionStatus.NotPointInTime);
    }

    [Fact]
    public async Task SelectedDates_KeepIndependentSnapshotsAndDoNotFillUnobservedVintageDays()
    {
        var a = new DateOnly(2020, 2, 15);
        var b = new DateOnly(2020, 2, 25);
        using var handler = new StubHttpMessageHandler(request =>
        {
            var uri = request.RequestUri!;
            var date = uri.Query.Contains("realtime_start=2020-02-15", StringComparison.Ordinal) ? a : b;
            var iso = date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            return Json(uri.AbsolutePath.EndsWith("/series", StringComparison.Ordinal) ? Metadata(date, date)
                : Page(date, date, 1, 1, 0, 2, Row(iso, iso, date == a ? "0" : ".")));
        });
        using var client = new HttpClient(handler);
        using var provider = new FredHistoricalDataProvider("synthetic-key", client);
        var dataset = await provider.GetEconomicDatasetAsync(new("UNRATE", From, Through,
            FredEconomicAcquisitionMode.SelectedVintageDates, VintageDates: [b, a], PageSize: 2), Clock);
        dataset.Slices.Select(slice => slice.VintageStart).Should().Equal(a, b);
        FredEconomicInformationAdmission.AtCompletedDate(dataset, a, 90).Observation!.Value.Should().Be(0m);
        FredEconomicInformationAdmission.AtCompletedDate(dataset, b, 90).Status.Should().Be(FredEconomicAdmissionStatus.Missing);
        FredEconomicInformationAdmission.AtCompletedDate(dataset, a.AddDays(1), 90).Status.Should().Be(FredEconomicAdmissionStatus.NotCovered);
    }

    [Fact]
    public async Task ConflictingRevisionIntervals_AreRejected()
    {
        using var handler = new StubHttpMessageHandler(request => Json(
            request.RequestUri!.AbsolutePath.EndsWith("/series", StringComparison.Ordinal) ? Metadata(Earliest, Cutoff)
            : Page(Earliest, Cutoff, 1, 2, 0, 2, Row("2020-02-15", "2020-02-25", "5.5"), Row("2020-02-20", "2020-02-28", "4.0"))));
        using var client = new HttpClient(handler);
        using var provider = new FredHistoricalDataProvider("synthetic-key", client);
        Func<Task> read = () => provider.GetEconomicDatasetAsync(new("UNRATE", From, Through,
            FredEconomicAcquisitionMode.AllVintages, Cutoff, PageSize: 2), Clock);
        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*conflicting*");
    }

    [Fact]
    public async Task UnsupportedTransformations_RefuseBeforeNetwork()
    {
        using var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("Must not send."));
        using var client = new HttpClient(handler);
        using var provider = new FredHistoricalDataProvider("synthetic-key", client);
        Func<Task> read = () => provider.GetEconomicDatasetAsync(new("UNRATE", From, Through,
            FredEconomicAcquisitionMode.AllVintages, Cutoff, Units: "pch"), Clock);
        await read.Should().ThrowAsync<NotSupportedException>();
        handler.CallCount.Should().Be(0);
    }

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    private static string Metadata(DateOnly start, DateOnly end) => JsonSerializer.Serialize(new
    {
        realtime_start = Iso(start),
        realtime_end = Iso(end),
        seriess = new[] { new { id = "UNRATE", realtime_start = Iso(start), realtime_end = Iso(end),
            units = "Percent", frequency = "Monthly", seasonal_adjustment = "Seasonally Adjusted" } }
    });
    private static string Page(DateOnly start, DateOnly end, int output, int count, int offset, int limit, params object[] observations) =>
        JsonSerializer.Serialize(new
        {
            realtime_start = Iso(start),
            realtime_end = Iso(end),
            observation_start = Iso(From),
            observation_end = Iso(Through),
            units = "lin",
            order_by = "observation_date",
            sort_order = "asc",
            output_type = output,
            count,
            offset,
            limit,
            observations
        });
    private static object Row(string start, string end, string value) => new
    { date = "2020-01-31", realtime_start = start, realtime_end = end, value };
    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2020, 3, 1, 12, 0, 0, TimeSpan.Zero);
    }
}
