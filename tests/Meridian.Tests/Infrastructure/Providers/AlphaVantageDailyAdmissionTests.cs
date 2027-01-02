using System.Net;
using Meridian.Core.Exceptions;
using Meridian.Infrastructure.Adapters.AlphaVantage;
using Meridian.Tests.TestHelpers;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

[Trait("Category", "Unit")]
public sealed class AlphaVantageDailyAdmissionTests
{
    private const string Valid = """
        {"Meta Data":{"1. Information":"Daily Time Series with Splits and Dividend Events","2. Symbol":"ABC","3. Last Refreshed":"2024-02-29","4. Output Size":"Full size"},
         "Time Series (Daily)":{
         "2024-02-29":{"1. open":"8","2. high":"12","3. low":"7","4. close":"10","5. adjusted close":"5","6. volume":"12","7. dividend amount":"0","8. split coefficient":"1"},
         "2024-02-28":{"1. open":"9","2. high":"13","3. low":"6","4. close":"11","5. adjusted close":"6","6. volume":"18","7. dividend amount":"1","8. split coefficient":"2"}}}
        """;

    private static readonly DateOnly Day = new(2024, 2, 29);

    [Theory]
    [InlineData("ABC", "OTHER")]
    [InlineData("\"0\"", "\"0.00000000000000000000000000001\"")]
    [InlineData("\"1\"", "\"1.00000000000000000000000000001\"")]
    [InlineData("2024-02-29\",", "2024-03-01\",")]
    [InlineData("2. Symbol", "unknown")]
    [InlineData("Full size", "Compact")]
    [InlineData("4. Output Size", "unknown")]
    [InlineData("Daily Time Series with Splits and Dividend Events", "Daily Prices")]
    [InlineData("Time Series (Daily)", "Time Series (Weekly)")]
    [InlineData("2024-02-28", "2024-02-29")]
    [InlineData("2024-02-28", "2024-02-30")]
    [InlineData("2024-02-28", "02/28/2024")]
    [InlineData("\"ABC\"", "\"OTHER\",\"2. Symbol\":\"ABC\"")]
    [InlineData("\"8\"", "\"0\",\"1. open\":\"8\"")]
    [InlineData("\"8\"", "\"8,000\"")]
    [InlineData("\"8\"", "\"8e2\"")]
    [InlineData("\"7\"", "\"9\"")]
    [InlineData("\"13\"", "\"10\"")]
    [InlineData("\"5\"", "\"0\"")]
    [InlineData("\"5\"", "\"79228162514264337593543950335\"")]
    [InlineData("5. adjusted close", "unknown")]
    [InlineData("7. dividend amount", "unknown")]
    [InlineData("8. split coefficient", "unknown")]
    [InlineData("\"1\"", "\"0\"")]
    [InlineData("\"2\"", "\"bad\"")]
    [InlineData("\"18\"", "false")]
    [InlineData("\"18\"", "\"9223372036854775808\"")]
    [InlineData("\"Meta Data\"", "\"Error Message\":\"sensitive\",\"Meta Data\"")]
    public async Task RejectsEntireResponseEvenWhenBadRowFallsOutsideRequestedDay(string original, string replacement)
    {
        var body = Valid.Replace(original, replacement, StringComparison.Ordinal);
        Assert.NotEqual(Valid, body);
        using var provider = Provider(body);
        var error = await Assert.ThrowsAsync<DataProviderException>(() => provider.GetDailyBarsAsync("ABC", Day, Day));
        Assert.DoesNotContain("sensitive", error.ToString());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"Meta Data":{"2. Symbol":"ABC","4. Output Size":"Full size"},"Time Series (Daily)":{}}""")]
    [InlineData("{")]
    [InlineData("""{"Information":"Thank you for using Alpha Vantage! This is a premium endpoint."}""")]
    [InlineData("""{"Information":"Invalid key sensitive"}""")]
    public async Task InvalidOrRefusedResponseIsNotNoData(string body)
    {
        using var provider = Provider(body);
        var error = await Assert.ThrowsAsync<DataProviderException>(() => provider.GetAdjustedDailyBarsAsync("ABC", null, null));
        Assert.DoesNotContain("sensitive", error.ToString());
    }

    [Theory]
    [InlineData(206)]
    [InlineData(200)]
    [InlineData(204)]
    public async Task RejectsIncompleteTransport(int status)
    {
        using var provider = Provider(Valid, response =>
        {
            response.StatusCode = (HttpStatusCode)status;
            if (status == 200)
                response.Content.Headers.ContentRange = new(0, 19, 30);
        });
        await Assert.ThrowsAsync<DataProviderException>(() => provider.GetDailyBarsAsync("ABC", null, null));
    }

    [Fact]
    public async Task ValidatesBoundsBeforeDispatchAndEscapesEachQueryValue()
    {
        const string key = "test+key&extra=1";
        using var handler = new StubHttpMessageHandler(request =>
        {
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            Assert.Equal(4, query.Count);
            Assert.Equal(key, query["apikey"].ToString());
            Assert.Equal("A&B", query["symbol"].ToString());
            return new(HttpStatusCode.OK) { Content = new StringContent(Valid.Replace("ABC", "a&b")) };
        });
        using var provider = new AlphaVantageHistoricalDataProvider(key, new HttpClient(handler),
            rateLimiterRegistry: AlphaVantageTestBudget.Create());
        await Assert.ThrowsAsync<ArgumentException>(() => provider.GetDailyBarsAsync("ABC", Day, Day.AddDays(-1)));
        Assert.Equal(0, handler.CallCount);
        var bar = Assert.Single(await provider.GetDailyBarsAsync(" a&b ", Day, Day));
        Assert.Equal("A&B", bar.Symbol);
        Assert.Equal(Day, bar.SessionDate);
        Assert.Equal((4m, 6m, 3.5m, 5m), (bar.Open, bar.High, bar.Low, bar.Close));
        Assert.Equal(12m, bar.TradedQuantity);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task TransportFailureDoesNotExposeRequestUri()
    {
        using var handler = new StubHttpMessageHandler(request => throw new HttpRequestException(request.RequestUri!.ToString()));
        using var provider = new AlphaVantageHistoricalDataProvider("sensitive", new HttpClient(handler),
            rateLimiterRegistry: AlphaVantageTestBudget.Create());
        var error = await Assert.ThrowsAsync<DataProviderException>(() => provider.GetDailyBarsAsync("ABC", Day, Day));
        Assert.DoesNotContain("sensitive", error.ToString());
    }

    [Fact]
    public async Task CurrentDailyResponseCannotSealTheSession()
    {
        // The fixture budget starts at 2026-11-11 00:00 UTC.
        using var provider = Provider(Valid.Replace("2024-02-29", "2026-11-10", StringComparison.Ordinal));
        var day = new DateOnly(2026, 11, 10);
        var result = await Meridian.Infrastructure.Adapters.Core.HistoricalAcquisitionEvidence.AcquireAsync(provider, "ABC", day, day);
        Assert.True(Assert.Single(result.Bars).AggregateWindow!.IsPartial);
        Assert.Equal(Meridian.ProviderSdk.HistoricalAcquisitionCompleteness.Partial, result.Attestation.Completeness);
    }

    [Fact]
    public async Task ValidFullResponseCanHaveNoRowsInWindow()
    {
        using var provider = Provider(Valid);
        Assert.Empty(await provider.GetDailyBarsAsync("ABC", Day.AddDays(1), null));
    }

    private static AlphaVantageHistoricalDataProvider Provider(string body, Action<HttpResponseMessage>? configure = null)
    {
        var handler = new StubHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            configure?.Invoke(response);
            return response;
        });
        return new("test", new HttpClient(handler), rateLimiterRegistry: AlphaVantageTestBudget.Create());
    }
}
