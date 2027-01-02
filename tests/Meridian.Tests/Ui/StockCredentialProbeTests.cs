using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Meridian.Contracts.Configuration;
using Meridian.Tests.TestHelpers;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

[Trait("Category", "Unit")]
public sealed class StockCredentialProbeTests
{
    private const string Overview = """{"status":"OK","results":{"ticker":"AAPL"}}""";
    private const string Latest = """
        {"symbol":"AAPL","trade":{"c":["@","T"],"i":689,"p":172.6,"s":100,"t":"2022-08-17T09:53:16.845580544Z","x":"P","z":"C"}}
        """;

    [Theory]
    [InlineData("""{"status":"OK"}""")]
    [InlineData("""{"status":"DELAYED","results":[]}""")]
    [InlineData("""{"status":"OK","results":{"ticker":"MSFT"}}""")]
    [InlineData("""{"status":"OK","error":"restricted","results":{"ticker":"AAPL"}}""")]
    [InlineData("""{"status":"ERROR","status":"OK","results":{"ticker":"AAPL"}}""")]
    public async Task PolygonVerificationNeedsAnAnswerForTheRequestedTicker(string json)
        => (await Probe(false, json)).Status.Should().Be(ProviderCredentialDraftStatusDto.Unavailable);

    [Theory]
    [InlineData("""{"trade":{"t":"2026-11-20T15:00:00Z"}}""")]
    [InlineData("""{"symbol":"AAPL","trade":{"t":"2026-11-20T15:00:00Z"}}""")]
    [InlineData("""{"symbol":"AAPL","trade":{"t":"invalid"}}""")]
    public async Task ATimestampAloneCannotEstablishSipAccess(string json)
        => (await Probe(true, json)).Status.Should().Be(ProviderCredentialDraftStatusDto.Unavailable);

    [Theory]
    [InlineData("AAPL", "MSFT")]
    [InlineData("689", "-1")]
    [InlineData("172.6", "0")]
    [InlineData("100", "-100")]
    [InlineData("100", "0")]
    [InlineData("100", "\"100\"")]
    [InlineData("172.6", "\"172.6\"")]
    [InlineData("\"symbol\"", "\"feed\":\"iex\",\"symbol\"")]
    [InlineData("\"symbol\"", "\"feed\":null,\"symbol\"")]
    [InlineData("\"symbol\"", "\"status\":\"ERROR\",\"symbol\"")]
    [InlineData("\"i\":", "\"u\":\"canceled\",\"i\":")]
    [InlineData("\"i\":", "\"u\":\"incorrect\",\"i\":")]
    [InlineData("\"i\":", "\"u\":\"unknown\",\"i\":")]
    [InlineData("\"@\",\"T\"", "\"@\",\"T\",\"I\"")]
    [InlineData("\"@\",\"T\"", "\"W\"")]
    [InlineData("\"@\",\"T\"", "\"M\"")]
    [InlineData("\"@\",\"T\"", "\"Q\"")]
    [InlineData("\"@\",\"T\"", "\"9\"")]
    [InlineData("\"@\",\"T\"", "\"B\",\"I\"")]
    [InlineData("\"C\"", "null")]
    [InlineData("\"P\"", "null")]
    [InlineData("[\"@\",\"T\"]", "[1]")]
    [InlineData(".845580544Z", "")]
    [InlineData("2022-", "9999-")]
    [InlineData("\"symbol\"", "\"error\":\"restricted\",\"symbol\"")]
    [InlineData("\"i\":", "\"i\":1,\"i\":")]
    public async Task AnInvalidTradeCannotVerifyTheSipRequest(string original, string damaged)
    {
        Latest.Should().Contain(original);
        (await Probe(true, Latest.Replace(original, damaged))).Status.Should().Be(ProviderCredentialDraftStatusDto.Unavailable);
    }

    [Theory]
    [InlineData("B", "A", ProviderCredentialDraftStatusDto.Unavailable)]
    [InlineData("B", "B", ProviderCredentialDraftStatusDto.Unavailable)]
    [InlineData("B", "C", ProviderCredentialDraftStatusDto.Verified)]
    [InlineData("F", "C", ProviderCredentialDraftStatusDto.Verified)]
    [InlineData("E", "A", ProviderCredentialDraftStatusDto.Verified)]
    [InlineData("E", "B", ProviderCredentialDraftStatusDto.Verified)]
    [InlineData("E", "C", ProviderCredentialDraftStatusDto.Unavailable)]
    [InlineData("@", "A", ProviderCredentialDraftStatusDto.Unavailable)]
    [InlineData(" ", "B", ProviderCredentialDraftStatusDto.Verified)]
    [InlineData("A", "A", ProviderCredentialDraftStatusDto.Unavailable)]
    [InlineData("@", "O", ProviderCredentialDraftStatusDto.Verified)]
    [InlineData("F", "O", ProviderCredentialDraftStatusDto.Unavailable)]
    [InlineData("T", "C", ProviderCredentialDraftStatusDto.Verified)]
    [InlineData("G", "C", ProviderCredentialDraftStatusDto.Unavailable)]
    public async Task LatestTradeConditionsDependOnTheTapeAndAllowValidCorrections(
        string flag, string tape, ProviderCredentialDraftStatusDto expected)
    {
        var json = Latest.Replace("\"i\":", "\"u\":\"corrected\",\"i\":")
            .Replace("\"@\",\"T\"", $"\"{flag}\"").Replace("\"C\"", $"\"{tape}\"");
        (await Probe(true, json)).Status.Should().Be(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AValidHistoricalExampleConfirmsOnlyTheSpecificRead(bool sip)
    {
        var result = await Probe(sip, sip ? Latest : Overview);
        result.Status.Should().Be(ProviderCredentialDraftStatusDto.Verified);
        result.Message.Should().ContainEquivalentOf(sip ? "latest trade" : "reference");
        result.Message.Should().NotContain("fixture");
    }

    [Theory]
    [InlineData(true, HttpStatusCode.Accepted, false)]
    [InlineData(true, HttpStatusCode.PartialContent, false)]
    [InlineData(true, HttpStatusCode.OK, true)]
    [InlineData(false, HttpStatusCode.Accepted, false)]
    [InlineData(false, HttpStatusCode.PartialContent, false)]
    [InlineData(false, HttpStatusCode.OK, true)]
    public async Task APartialHttpResponseLeavesAccessUnknown(bool sip, HttpStatusCode status, bool range)
        => (await Probe(sip, sip ? Latest : Overview, status, range)).Status.Should().Be(ProviderCredentialDraftStatusDto.Unavailable);

    [Theory]
    [InlineData(true, HttpStatusCode.Unauthorized)]
    [InlineData(true, HttpStatusCode.Forbidden)]
    [InlineData(false, HttpStatusCode.Unauthorized)]
    [InlineData(false, HttpStatusCode.Forbidden)]
    public async Task RefusalIsConclusiveEvenWithASuccessShapedBody(bool sip, HttpStatusCode status)
        => (await Probe(sip, sip ? Latest : Overview, status)).Status.Should().Be(ProviderCredentialDraftStatusDto.Rejected);

    private static async Task<ProviderCredentialDraftVerificationResultDto> Probe(
        bool sip, string json, HttpStatusCode status = HttpStatusCode.OK, bool range = false)
    {
        using var handler = new StubHttpMessageHandler(request =>
        {
            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri!.Host.Should().Be(sip ? "data.alpaca.markets" : "api.polygon.io");
            request.RequestUri.AbsoluteUri.Should().NotContain("fixture");
            if (sip)
            {
                request.RequestUri.PathAndQuery.Should().Be("/v2/stocks/AAPL/trades/latest?feed=sip");
                request.Headers.GetValues("APCA-API-KEY-ID").Should().Equal("fixture-id");
                request.Headers.GetValues("APCA-API-SECRET-KEY").Should().Equal("fixture-secret");
            }
            else
                request.Headers.Authorization!.ToString().Should().Be("Bearer fixture");
            var response = new HttpResponseMessage(status) { Content = new StringContent(json) };
            if (range)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 9, 100);
            return response;
        });
        var probe = new ProviderCredentialProbe(new Clients(handler));
        var result = sip
            ? await probe.VerifySipAsync(new Dictionary<string, string> { ["KeyId"] = "fixture-id", ["SecretKey"] = "fixture-secret" }, default)
            : await probe.VerifyAsync("polygon", new Dictionary<string, string> { ["ApiKey"] = "fixture" }, "default", null, default);
        handler.CallCount.Should().Be(1);
        return result;
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
