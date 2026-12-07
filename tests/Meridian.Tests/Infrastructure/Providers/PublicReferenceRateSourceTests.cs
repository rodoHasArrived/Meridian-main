using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Ecb;
using Meridian.Infrastructure.Adapters.NewYorkFed;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// The New York Fed and ECB sources read synthetic responses shaped like the publishers' documented
/// formats. No publisher is contacted.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PublicReferenceRateSourceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);

    // Friday 27 November and Monday 30 November 2026; the weekend in between has no fixing.
    private const string SofrResponse = """
        { "refRates": [
          { "effectiveDate": "2026-11-30", "type": "SOFR", "percentRate": 4.03, "percentPercentile1": 3.94, "revisionIndicator": "" },
          { "effectiveDate": "2026-11-27", "type": "SOFR", "percentRate": 3.98, "percentPercentile1": 3.92, "revisionIndicator": "Y" }
        ] }
        """;

    [Fact]
    public async Task NewYorkFed_ReadsSofrInPublisherUnits_AndLeavesTheWeekendAbsent()
    {
        string? requested = null;
        using var handler = new StubHttpMessageHandler(request =>
        {
            requested = request.RequestUri!.ToString();
            return Respond(SofrResponse, "application/json");
        });
        var provider = new NewYorkFedReferenceRateProvider(new HttpClient(handler), new FakeTimeProvider(Now));

        var observations = await provider.GetRateObservationsAsync("sofr", new(2026, 11, 27), new(2026, 11, 30));

        requested.Should().Be("https://markets.newyorkfed.org/api/rates/secured/sofr/search.json?startDate=2026-11-27&endDate=2026-11-30");
        observations.Select(static o => o.ObservationDate).Should().Equal(new DateOnly(2026, 11, 27), new DateOnly(2026, 11, 30));
        var friday = observations[0];
        friday.Value.Should().Be(3.98m);
        friday.OriginalValue.Should().Be("3.98");
        friday.Unit.Should().Be(SecurityRateUnit.Percent);
        friday.Kind.Should().Be(SecurityRateObservationKind.ObservedFixing);
        friday.Currency.Should().Be("USD");
        friday.SeriesId.Should().Be("SOFR");
        friday.PublishedAt.Should().BeNull("the API does not state when the rate was published");
        friday.RetrievedAt.Should().Be(Now);
        friday.Transformation.Should().Contain("revision indicator 'Y'");
        observations[1].Transformation.Should().NotContain("revision");
        RateUnitNormalizer.ToFractionOrNull(observations[1].Value, observations[1].Unit).Should().Be(0.0403m);
    }

    [Fact]
    public async Task NewYorkFed_ReadsTheNamedSofrAverage_NotTheIndexLevel()
    {
        using var handler = new StubHttpMessageHandler(_ => Respond("""
            { "refRates": [ { "effectiveDate": "2026-12-04", "type": "SOFRAI", "average30day": 3.93536, "average90day": 3.88915, "average180day": 3.78526, "index": 1.26979852 } ] }
            """, "application/json"));
        var provider = new NewYorkFedReferenceRateProvider(new HttpClient(handler), new FakeTimeProvider(Now));

        var observation = (await provider.GetRateObservationsAsync("SOFR90DAYAVG", new(2026, 12, 4), new(2026, 12, 4))).Single();

        observation.Value.Should().Be(3.88915m);
        observation.SeriesId.Should().Be("SOFR90DAYAVG");
    }

    [Fact]
    public async Task NewYorkFed_LeavesADateWithoutAValueOut_InsteadOfReadingZero()
    {
        using var handler = new StubHttpMessageHandler(_ => Respond("""
            { "refRates": [ { "effectiveDate": "2026-11-30", "type": "EFFR", "percentRate": null }, { "effectiveDate": "2026-11-27", "type": "EFFR" } ] }
            """, "application/json"));
        var provider = new NewYorkFedReferenceRateProvider(new HttpClient(handler), new FakeTimeProvider(Now));

        (await provider.GetRateObservationsAsync("EFFR", new(2026, 11, 27), new(2026, 11, 30))).Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{ "refRates": [ { "effectiveDate": "2026-11-30", "type": "BGCR", "percentRate": 4.01 } ] }""", typeof(InvalidOperationException))]
    [InlineData("""{ "refRates": [ { "effectiveDate": "2026-11-30", "type": "SOFR", "percentRate": 4.03 }, { "effectiveDate": "2026-11-30", "type": "SOFR", "percentRate": 4.05 } ] }""", typeof(InvalidOperationException))]
    [InlineData("""{ "refRates": [ { "effectiveDate": "2026-11-30", "type": "SOFR", "percentRate": "4.03" } ] }""", typeof(JsonException))]
    [InlineData("""{ "rates": [] }""", typeof(JsonException))]
    public async Task NewYorkFed_RejectsTheWholeResponse_WhenAnyRowCannotBeTrusted(string json, Type expected)
    {
        using var handler = new StubHttpMessageHandler(_ => Respond(json, "application/json"));
        var provider = new NewYorkFedReferenceRateProvider(new HttpClient(handler), new FakeTimeProvider(Now));

        var read = () => provider.GetRateObservationsAsync("SOFR", new(2026, 11, 27), new(2026, 11, 30));

        (await read.Should().ThrowAsync<Exception>()).Which.Should().BeAssignableTo(expected);
    }

    [Fact]
    public async Task NewYorkFed_RefusesUnknownSeriesAndOverlongWindows_WithoutARequest()
    {
        using var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("must not be called"));
        var provider = new NewYorkFedReferenceRateProvider(new HttpClient(handler), new FakeTimeProvider(Now));

        await FluentActions.Invoking(() => provider.GetRateObservationsAsync("DGS10", null, null)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Invoking(() => provider.GetRateObservationsAsync("SOFR", new(2024, 1, 1), new(2026, 1, 1))).Should().ThrowAsync<ArgumentException>();
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task NewYorkFed_ReportsAServerFailure_AsAFailedRead()
    {
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var provider = new NewYorkFedReferenceRateProvider(new HttpClient(handler), new FakeTimeProvider(Now));

        await FluentActions.Invoking(() => provider.GetRateObservationsAsync("SOFR", new(2026, 11, 27), new(2026, 11, 30)))
            .Should().ThrowAsync<HttpRequestException>();
    }

    // The ECB's own column layout; TITLE_COMPL is quoted because it contains commas.
    private const string EcbHeader = "KEY,FREQ,CURRENCY,CURRENCY_DENOM,EXR_TYPE,EXR_SUFFIX,TIME_PERIOD,OBS_VALUE,OBS_STATUS,OBS_CONF,TITLE,TITLE_COMPL,UNIT\n";

    private static string EcbRow(string currency, string date, string value, string status = "A") =>
        $"EXR.D.{currency}.EUR.SP00.A,D,{currency},EUR,SP00,A,{date},{value},{status},F,{currency}/Euro,\"ECB reference exchange rate, {currency}/Euro, 2.15 pm (C.E.T.)\",{currency}\n";

    [Fact]
    public async Task Ecb_ReadsFixingsPerEuro_KeepingQuotedTitlesAndExcludingNonNormalValues()
    {
        string? requested = null;
        using var handler = new StubHttpMessageHandler(request =>
        {
            requested = request.RequestUri!.ToString();
            return Respond(EcbHeader + EcbRow("GBP", "2026-11-30", "0.8349") + EcbRow("USD", "2026-11-30", "1.0894")
                + EcbRow("USD", "2026-11-27", "1.0957") + EcbRow("GBP", "2026-11-27", "", "M") + EcbRow("GBP", "2026-11-26", "0.84", "E"), "text/csv");
        });
        var source = new EcbReferenceFxSource(new HttpClient(handler), new FakeTimeProvider(Now));

        var batch = await source.GetFixingsAsync(["usd", "gbp", "EUR"], new(2026, 11, 26), new(2026, 11, 30));

        requested.Should().Be("https://data-api.ecb.europa.eu/service/data/EXR/D.GBP+USD.EUR.SP00.A?startPeriod=2026-11-26&endPeriod=2026-11-30&format=csvdata");
        batch.Fixings.Select(static f => (f.QuoteCurrency, f.FixingDate, f.Rate)).Should().Equal(
            ("USD", new DateOnly(2026, 11, 27), 1.0957m),
            ("GBP", new DateOnly(2026, 11, 30), 0.8349m),
            ("USD", new DateOnly(2026, 11, 30), 1.0894m));
        batch.ExcludedRowCount.Should().Be(2, "a missing value and an estimated value are not fixings");
        batch.Fixings.Should().OnlyContain(static f => f.BaseCurrency == "EUR" && f.Publisher == "ecb");
        batch.Fixings[0].FixingDescription.Should().Be("ECB reference exchange rate, USD/Euro, 2.15 pm (C.E.T.)");
        batch.Fixings[0].SeriesKey.Should().Be("EXR.D.USD.EUR.SP00.A");
        batch.ResponseSha256.Should().HaveLength(64);
        batch.RetrievedAt.Should().Be(Now);
    }

    [Fact]
    public async Task Ecb_TreatsAnEmptyWindowAndAnUnknownSeriesAsNoFixings()
    {
        using var empty = new StubHttpMessageHandler(_ => Respond(string.Empty, "text/csv"));
        (await new EcbReferenceFxSource(new HttpClient(empty)).GetFixingsAsync(["USD"], new(2026, 12, 5), new(2026, 12, 6)))
            .Fixings.Should().BeEmpty();
        using var notFound = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        (await new EcbReferenceFxSource(new HttpClient(notFound)).GetFixingsAsync(["XAU"], new(2026, 12, 1), new(2026, 12, 4)))
            .Fixings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("EXR.D.USD.GBP.SP00.A,D,USD,GBP,SP00,A,2026-11-30,1.3,A,F,t,t,USD\n")]
    [InlineData("EXR.D.JPY.EUR.SP00.A,D,JPY,EUR,SP00,A,2026-11-30,170.1,A,F,t,t,JPY\n")]
    [InlineData("EXR.D.USD.EUR.SP00.A,D,USD,EUR,SP00,A,2026-11-30,-1.0894,A,F,t,t,USD\n")]
    [InlineData("EXR.D.USD.EUR.SP00.A,D,USD,EUR,SP00,A,2026-11-30,1.0894,A,F,t,t\n")]
    public async Task Ecb_RejectsTheWholeResponse_WhenAnyRowCannotBeTrusted(string row)
    {
        using var handler = new StubHttpMessageHandler(_ => Respond(EcbHeader + EcbRow("USD", "2026-11-27", "1.0957") + row, "text/csv"));
        var source = new EcbReferenceFxSource(new HttpClient(handler));

        await FluentActions.Invoking(() => source.GetFixingsAsync(["USD"], new(2026, 11, 27), new(2026, 11, 30)))
            .Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData("US")]
    [InlineData("USD+GBP")]
    [InlineData("../x")]
    public async Task Ecb_RefusesCurrencyCodesThatAreNotPlainCodes_WithoutARequest(string code)
    {
        using var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("must not be called"));
        await FluentActions.Invoking(() => new EcbReferenceFxSource(new HttpClient(handler)).GetFixingsAsync([code], new(2026, 11, 27), new(2026, 11, 30)))
            .Should().ThrowAsync<ArgumentException>();
        handler.CallCount.Should().Be(0);
    }

    private static HttpResponseMessage Respond(string body, string mediaType) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) };
}
