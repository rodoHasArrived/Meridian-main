using System.Net;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Fred;
using Meridian.Tests.TestHelpers;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.FredFixedIncomeFixture;

namespace Meridian.Tests.Infrastructure.Providers;

[Trait("Category", "Unit")]
public sealed class FredFixedIncomeAdmissionTests
{
    private const string Day = "2024-02-29";
    private const string Vintage = "2024-03-01";
    private static readonly DateOnly From = new(2024, 2, 28);
    private static readonly DateOnly Through = From.AddDays(1);
    private static readonly DateOnly AsOf = Through.AddDays(1);
    private static readonly FredEconomicSeriesDefinition Fixing = new("SOFR", "SOFR",
        BondMarketObservationKind.Fixing, BondMarketValueUnit.Percent, "synthetic", "USD");
    private static readonly string Valid = Page(Vintage, "2024-02-28", Day,
        Row("2024-02-28", "-0.1250", Vintage), Row(Day, "0.00", Vintage));

    [Theory]
    [InlineData("DGS10", SecurityRateObservationKind.TreasuryConstantMaturityYield)]
    [InlineData("GS2", SecurityRateObservationKind.TreasuryConstantMaturityYield)]
    [InlineData("GSOTHER", SecurityRateObservationKind.EconomicObservation)]
    [InlineData("DGS10EXTRA", SecurityRateObservationKind.EconomicObservation)]
    [InlineData("SOFR", SecurityRateObservationKind.ObservedFixing)]
    public async Task OnlyRecognizedBenchmarksReceiveUsdSemantics(string series, SecurityRateObservationKind expected)
    {
        using var provider = Provider(Metadata(Vintage, series, frequency: series == "GS2" ? "Monthly" : "Daily"), Valid);
        var rates = await provider.GetRateObservationsAsync(series.ToLowerInvariant(), From, Through);
        Assert.Equal(2, rates.Count);
        Assert.Equal("-0.1250", rates[0].OriginalValue);
        Assert.Equal(-0.125m, rates[0].Value);
        Assert.Equal(0m, rates[1].Value);
        Assert.All(rates, row =>
        {
            Assert.Equal(expected, row.Kind);
            Assert.Equal(expected == SecurityRateObservationKind.EconomicObservation ? null : "USD", row.Currency);
            Assert.Null(row.PublishedAt);
        });
    }

    [Theory]
    [InlineData("\"count\":2", "\"count\":1")]
    [InlineData("\"count\":2", "\"count\":3")]
    [InlineData("\"count\":2", "\"count\":\"2\"")]
    [InlineData("\"offset\":0", "\"offset\":1")]
    [InlineData("\"limit\":100000", "\"limit\":2")]
    [InlineData("\"output_type\":1", "\"output_type\":2")]
    [InlineData("\"lin\"", "\"pch\"")]
    [InlineData("\"asc\"", "\"desc\"")]
    [InlineData("\"observations\":", "\"series_id\":\"OTHER\",\"observations\":")]
    [InlineData("\"observations\":", "\"error_code\":400,\"observations\":")]
    [InlineData("\"date\":\"2024-02-29\"", "\"date\":\"2024-02-28\"")]
    [InlineData("\"date\":\"2024-02-29\"", "\"date\":\"2024-02-27\"")]
    [InlineData("\"date\":\"2024-02-29\"", "\"date\":\"2024-02-30\"")]
    [InlineData("\"9999-12-31\"", "\"2024-02-29\"")]
    [InlineData("\"0.00\"", "\"0\",\"value\":\"0.00\"")]
    [InlineData("\"0.00\"", "\"0.00000000000000000000000000001\"")]
    [InlineData("\"0.00\"", "\"1,234\"")]
    [InlineData("\"0.00\"", "null")]
    [InlineData("\"0.00\"", "\"\"")]
    [InlineData("\"0.00\"", "1.5")]
    public async Task InvalidEvidenceCannotReturnAnEarlierValidRate(string original, string replacement)
    {
        var body = Valid.Replace(original, replacement, StringComparison.Ordinal);
        Assert.NotEqual(Valid, body);
        using var provider = Provider(Metadata(Vintage), body);
        await Assert.ThrowsAsync<InvalidDataException>(() => provider.GetRateObservationsAsync("SOFR", From, Through));
    }

    [Theory]
    [InlineData("OTHER", "Percent", Vintage)]
    [InlineData("SOFR", "Basis Points", Vintage)]
    [InlineData("SOFR", "Percent", "2024-03-02")]
    public async Task ReviewedFixingRefusesContradictoryMetadataBeforeFetchingRows(string id, string units, string day)
    {
        using var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal("/fred/series", request.RequestUri!.AbsolutePath);
            return Json(Metadata(day, id, units));
        });
        using var provider = new FredHistoricalDataProvider("test", new HttpClient(handler));
        await Assert.ThrowsAsync<InvalidDataException>(() => provider.GetEconomicObservationsAsync(Fixing, From, Through, AsOf));
        Assert.Equal(1, handler.CallCount);
    }

    [Theory]
    [InlineData("Daily", "Monthly")]
    [InlineData("Not Seasonally Adjusted", "Seasonally Adjusted")]
    [InlineData(Vintage, "2024-02-28")]
    public async Task RejectsStaleOrIncompatibleBenchmarkMetadata(string original, string replacement)
    {
        using var provider = Provider(Metadata(Vintage).Replace(original, replacement, StringComparison.Ordinal), Valid);
        await Assert.ThrowsAsync<InvalidDataException>(() => provider.GetRateObservationsAsync("SOFR", From, Through));
    }

    [Fact]
    public async Task EarlierVintageCannotProveAFutureFixing()
    {
        using var provider = Provider(Metadata(Vintage), Page(Vintage, "2024-02-28", Day, Row(Day, "5.25", "2024-02-28")));
        await Assert.ThrowsAsync<InvalidDataException>(() => provider.GetEconomicObservationsAsync(Fixing, From, Through, AsOf));
    }

    [Fact]
    public async Task InvalidBindingsAndReversedWindowsConsumeNoRequest()
    {
        using var handler = new StubHttpMessageHandler(_ => throw new Exception("Unexpected request"));
        using var provider = new FredHistoricalDataProvider("test", new HttpClient(handler));
        foreach (var binding in new[] { Fixing with { SeriesId = "DGS10" }, Fixing with { Currency = "EUR" },
            Fixing with { Unit = BondMarketValueUnit.AnnualFraction } })
            await Assert.ThrowsAsync<ArgumentException>(() => provider.GetEconomicObservationsAsync(binding, From, Through, AsOf));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.GetRateObservationsAsync("SOFR", Through, From));
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task ReviewedIndexKeepsNativeLevelAndOriginalEvidence()
    {
        var metadata = Metadata(Vintage, "CPIAUCNS", "Index 1982-1984=100", "Monthly");
        var page = Page(Vintage, "2024-02-28", Day, Row(Day, "318.250", Vintage));
        using var provider = Provider(metadata, page);
        var index = new FredEconomicSeriesDefinition("CPIAUCNS", "CPI-U", BondMarketObservationKind.InflationIndex,
            BondMarketValueUnit.IndexLevel, "synthetic", "USD");
        var result = await provider.GetEconomicObservationsAsync(index, From, Through, AsOf);
        var row = Assert.Single(result.Observations);
        Assert.Equal(318.250m, row.Value);
        Assert.Equal(BondMarketValueUnit.IndexLevel, row.Unit);
        Assert.Equal(metadata, result.Metadata!.RawJson);
        Assert.Equal(page, result.RawResponseJson);
    }

    [Theory]
    [InlineData(206)]
    [InlineData(200)]
    public async Task PartialTransportCannotBecomeAReceipt(int status)
    {
        using var provider = Provider(Metadata(Vintage), Valid, response =>
        {
            response.StatusCode = (HttpStatusCode)status;
            if (status == 200)
                response.Content.Headers.ContentRange = new(0, 10, 20);
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => provider.GetEconomicObservationsAsync(Fixing, From, Through, AsOf));
    }

    [Fact]
    public async Task CancellationAfterFinalResponseCannotProduceAnIntakeResult()
    {
        using var stop = new CancellationTokenSource();
        using var provider = Provider(Metadata(Vintage), Valid, _ => stop.Cancel());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.GetEconomicObservationsAsync(Fixing, From, Through, AsOf, stop.Token));
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static FredHistoricalDataProvider Provider(string metadata, string page, Action<HttpResponseMessage>? configure = null)
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/fred/series")
                return Json(metadata);
            Assert.Contains("realtime_start=" + Vintage, request.RequestUri.Query);
            Assert.Contains("realtime_end=" + Vintage, request.RequestUri.Query);
            var response = Json(page);
            configure?.Invoke(response);
            return response;
        });
        return new("test", new HttpClient(handler)) { RateClock = OnDay(Vintage) };
    }
}
