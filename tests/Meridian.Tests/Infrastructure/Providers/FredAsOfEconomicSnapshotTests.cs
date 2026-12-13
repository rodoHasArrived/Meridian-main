using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Infrastructure.Adapters.Fred;
using Meridian.Tests.TestHelpers;

namespace Meridian.Tests.Infrastructure.Providers;

[Trait("Category", "Unit")]
public sealed class FredAsOfEconomicSnapshotTests
{
    private static readonly DateOnly From = new(2020, 1, 1);
    private static readonly DateOnly Through = new(2020, 1, 3);
    private static readonly DateOnly AsOf = new(2020, 2, 15);
    private static readonly TimeProvider Clock = new FixedClock();

    [Fact]
    public async Task AsOfSnapshot_RetainsAllPagesAndDistinguishesZeroFromMissing()
    {
        var first = Page(3, 0, 2, Row("2020-01-01", "0"), Row("2020-01-02", "."));
        var second = Page(3, 2, 2, Row("2020-01-03", "5.5"));
        var metadata = Metadata();
        using var handler = new StubHttpMessageHandler(request =>
        {
            var uri = request.RequestUri!;
            uri.Query.Should().Contain("realtime_start=2020-02-15").And.Contain("realtime_end=2020-02-15");
            if (uri.AbsolutePath.EndsWith("/series", StringComparison.Ordinal))
                return Json(metadata);
            uri.Query.Should().Contain("output_type=1").And.Contain("units=lin");
            return Json(uri.Query.Contains("offset=0", StringComparison.Ordinal) ? first : second);
        });
        using var client = new HttpClient(handler);
        using var provider = new FredHistoricalDataProvider("synthetic-key", client);
        var result = await provider.GetAsOfEconomicSnapshotAsync("unrate", From, Through, AsOf, 2, Clock);
        result.SeriesId.Should().Be("UNRATE");
        result.NativeUnits.Should().Be("Percent");
        result.Observations.Select(row => row.Value).Should().Equal(0m, null, 5.5m);
        result.Observations.Select(row => row.OriginalValue).Should().Equal("0", ".", "5.5");
        result.Pages.Select(page => page.RawJson).Should().Equal(first, second);
        result.Pages.Select(page => page.Sha256).Should().Equal(Sha256Digest.ComputeUtf8(first), Sha256Digest.ComputeUtf8(second));
        result.Metadata.Sha256.Should().Be(Sha256Digest.ComputeUtf8(metadata));
        result.RetrievedAt.Should().Be(Clock.GetUtcNow());
        handler.CallCount.Should().Be(3);
    }

    [Fact]
    public async Task AsOfSnapshot_RejectsWrongSeriesMetadataBeforeReadingObservations()
    {
        using var handler = new StubHttpMessageHandler(_ => Json(Metadata("OTHER")));
        using var client = new HttpClient(handler);
        using var provider = new FredHistoricalDataProvider("synthetic-key", client);
        Func<Task> request = () => provider.GetAsOfEconomicSnapshotAsync("UNRATE", From, Through, AsOf, 2, Clock);
        await request.Should().ThrowAsync<InvalidDataException>().WithMessage("*series identity*");
        handler.CallCount.Should().Be(1);
    }

    [Theory]
    [InlineData("repeated-offset")]
    [InlineData("changed-count")]
    [InlineData("empty-page")]
    [InlineData("duplicate-date")]
    [InlineData("missing-vintage")]
    [InlineData("future-vintage")]
    [InlineData("malformed-value")]
    [InlineData("out-of-window")]
    public async Task AsOfSnapshot_RefusesWholeAcquisitionOnInvalidSecondPage(string scenario)
    {
        var first = Page(3, 0, 2, Row("2020-01-01", "5.5"), Row("2020-01-02", "4.0"));
        var second = scenario switch
        {
            "repeated-offset" => Page(3, 0, 2, Row("2020-01-03", "3.0")),
            "changed-count" => Page(4, 2, 2, Row("2020-01-03", "3.0")),
            "empty-page" => Page(3, 2, 2),
            "duplicate-date" => Page(3, 2, 2, Row("2020-01-02", "3.0")),
            "missing-vintage" => Page(3, 2, 2, new { date = "2020-01-03", value = "3.0" }),
            "future-vintage" => Page(3, 2, 2, Row("2020-01-03", "3.0", "2020-02-16")),
            "malformed-value" => Page(3, 2, 2, Row("2020-01-03", "bad")),
            "out-of-window" => Page(3, 2, 2, Row("2020-01-04", "3.0")),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        using var handler = new StubHttpMessageHandler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/series", StringComparison.Ordinal))
                return Json(Metadata());
            return Json(uri.Query.Contains("offset=0", StringComparison.Ordinal) ? first : second);
        });
        using var client = new HttpClient(handler);
        using var provider = new FredHistoricalDataProvider("synthetic-key", client);
        Func<Task> request = () => provider.GetAsOfEconomicSnapshotAsync("UNRATE", From, Through, AsOf, 2, Clock);
        await request.Should().ThrowAsync<InvalidDataException>();
        handler.CallCount.Should().Be(3);
    }

    [Fact]
    public async Task AsOfSnapshot_ExplicitEmptyPopulationIsSuccessful()
    {
        using var handler = new StubHttpMessageHandler(request => Json(
            request.RequestUri!.AbsolutePath.EndsWith("/series", StringComparison.Ordinal)
                ? Metadata() : Page(0, 0, 2)));
        using var client = new HttpClient(handler);
        using var provider = new FredHistoricalDataProvider("synthetic-key", client);
        var result = await provider.GetAsOfEconomicSnapshotAsync("UNRATE", From, Through, AsOf, 2, Clock);
        result.Observations.Should().BeEmpty();
        result.Pages.Should().ContainSingle();
    }

    [Fact]
    public async Task AsOfSnapshot_DifferentHistoricalCutoffsRetainDifferentValues()
    {
        using var handler = new StubHttpMessageHandler(request =>
        {
            var uri = request.RequestUri!;
            var (date, value) = uri.Query.Contains("realtime_start=2020-02-15", StringComparison.Ordinal)
                ? ("2020-02-15", "5.5") : uri.Query.Contains("realtime_start=2020-02-20", StringComparison.Ordinal)
                    ? ("2020-02-20", "4.0") : ("2020-02-25", "3.0");
            var json = uri.AbsolutePath.EndsWith("/series", StringComparison.Ordinal)
                ? Metadata() : Page(1, 0, 2, Row("2020-01-01", value));
            return Json(json.Replace("2020-02-15", date, StringComparison.Ordinal));
        });
        using var client = new HttpClient(handler);
        using var provider = new FredHistoricalDataProvider("synthetic-key", client);
        var first = await provider.GetAsOfEconomicSnapshotAsync("UNRATE", From, Through, AsOf, 2, Clock);
        var revised = await provider.GetAsOfEconomicSnapshotAsync("UNRATE", From, Through, new(2020, 2, 20), 2, Clock);
        var latest = await provider.GetAsOfEconomicSnapshotAsync("UNRATE", From, Through, new(2020, 2, 25), 2, Clock);
        first.Observations.Should().ContainSingle().Which.Value.Should().Be(5.5m);
        revised.Observations.Should().ContainSingle().Which.Value.Should().Be(4.0m);
        latest.Observations.Should().ContainSingle().Which.Value.Should().Be(3.0m);
        new[] { first.Pages[0].Sha256, revised.Pages[0].Sha256, latest.Pages[0].Sha256 }.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task AsOfSnapshot_CancellationDuringPaginationDoesNotReturnPartialDataset()
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = new StubHttpMessageHandler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/series", StringComparison.Ordinal))
                return Json(Metadata());
            if (uri.Query.Contains("offset=0", StringComparison.Ordinal))
                return Json(Page(3, 0, 2, Row("2020-01-01", "5.5"), Row("2020-01-02", "4.0")));
            cancellation.Cancel();
            return Json(Page(3, 2, 2, Row("2020-01-03", "3.0")));
        });
        using var client = new HttpClient(handler);
        using var provider = new FredHistoricalDataProvider("synthetic-key", client);
        Func<Task> request = () => provider.GetAsOfEconomicSnapshotAsync("UNRATE", From, Through, AsOf, 2, Clock, cancellation.Token);
        await request.Should().ThrowAsync<OperationCanceledException>();
    }

    private static object Row(string date, string value, string vintage = "2020-02-15") => new
    { date, value, realtime_start = vintage, realtime_end = vintage };

    private static string Metadata(string id = "UNRATE") => JsonSerializer.Serialize(new
    {
        realtime_start = "2020-02-15",
        realtime_end = "2020-02-15",
        seriess = new[] { new { id, realtime_start = "2020-02-15", realtime_end = "2020-02-15",
            units = "Percent", frequency = "Daily", seasonal_adjustment = "Not Seasonally Adjusted" } }
    });

    private static string Page(int count, int offset, int limit, params object[] observations) => JsonSerializer.Serialize(new
    {
        realtime_start = "2020-02-15",
        realtime_end = "2020-02-15",
        observation_start = "2020-01-01",
        observation_end = "2020-01-03",
        units = "lin",
        output_type = 1,
        sort_order = "asc",
        order_by = "observation_date",
        count,
        offset,
        limit,
        observations
    });

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2020, 3, 1, 12, 0, 0, TimeSpan.Zero);
    }
}
