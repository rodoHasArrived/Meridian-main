#if WINDOWS
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.AssetOperations;
using Meridian.Ui.Services;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Wpf.Services;
using Meridian.Wpf.Tests.ViewModels;

namespace Meridian.Wpf.Tests.Services;

public sealed class WorkstationAssetValuationApiClientTests
{
    [Fact]
    public async Task Calculate_ForwardsExactScopeAndSettlement_AndReadsExactDecimalStrings()
    {
        Uri? sent = null;
        using var api = new ApiClientService(new Factory(new Handler(message => { sent = message.RequestUri; return Json(BondPositionValuationFixture.Result()); })));
        var request = BondPositionValuationFixture.Request() with { SelectionReceiptId = BondPositionValuationFixture.ReceiptId };
        var response = await new WorkstationSecurityMasterApiClient(api).GetAssetMarketValuationAsync(request);
        response.Success.Should().BeTrue(response.ErrorMessage);
        response.Data!.BondExplanation!.MarketOverBookDifference.Should().Be(10000.00m);
        response.Data.BondExplanation.ComparableCarryingValue.Should().Be(985000.00m);
        sent!.AbsolutePath.Should().Be($"/api/workstation/assets/{request.SecurityId:D}/market-valuation");
        sent.Query.Should().Contain("settlementDate=2026-04-01").And.Contain("economicStateVersion=1")
            .And.Contain("selectionReceiptId=" + BondPositionValuationFixture.ReceiptId.ToString("D"));
        sent.Query.Should().NotContain("price=").And.NotContain("carryingAmount=");
    }

    [Fact]
    public async Task RetainPostsOnlyPinnedRequestAndExpectedIdentity_ReopenUsesOriginalIdAndScope()
    {
        var messages = new List<(HttpMethod Method, Uri Uri, string? Body)>();
        using var api = new ApiClientService(new Factory(new AsyncHandler(async message =>
        {
            messages.Add((message.Method, message.RequestUri!, message.Content is null ? null : await message.Content.ReadAsStringAsync()));
            return Json(BondPositionValuationFixture.Retained());
        })));
        var client = new WorkstationSecurityMasterApiClient(api);
        var request = BondPositionValuationFixture.Request() with { SelectionReceiptId = BondPositionValuationFixture.ReceiptId };
        (await client.RetainAssetMarketValuationAsync(new(request, BondPositionValuationFixture.Hash))).Success.Should().BeTrue();
        var reopened = await client.GetRetainedAssetMarketValuationAsync(request, BondPositionValuationFixture.Hash);
        reopened.Success.Should().BeTrue();
        reopened.Data!.Result.Price.Should().Be(98m);
        messages[0].Method.Should().Be(HttpMethod.Post);
        messages[0].Body.Should().Contain("expectedCalculationId").And.Contain(BondPositionValuationFixture.Hash).And.Contain("selectionReceiptId");
        messages[0].Body.Should().NotContain("marketValue").And.NotContain("carryingAmount");
        messages[1].Method.Should().Be(HttpMethod.Get);
        messages[1].Uri.AbsolutePath.Should().EndWith("/retained/" + BondPositionValuationFixture.Hash);
        messages[1].Uri.Query.Should().Contain("accountId=" + BondPositionValuationFixture.AccountId).And.NotContain("economicStateId").And.NotContain("settlementDate");
    }

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
    { Content = new StringContent(JsonSerializer.Serialize(value, UiEndpoints.CreateEndpointJsonOptions()), Encoding.UTF8, "application/json") };
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    { public HttpClient CreateClient(string name) => new(handler, disposeHandler: false); }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(response(request)); }
    private sealed class AsyncHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> response) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => response(request); }
}
#endif
