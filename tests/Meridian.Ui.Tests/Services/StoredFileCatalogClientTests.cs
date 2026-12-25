using System.Net;
using System.Text;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Ui.Services;

namespace Meridian.Ui.Tests.Services;

public sealed class StoredFileCatalogClientTests
{
    [Fact]
    public async Task LoadAsync_ReadsTheCatalogThroughTheDataQueryRoute_AndKeepsMissingFactsMissing()
    {
        string? requested = null;
        string? sent = null;
        var result = await LoadAsync(HttpStatusCode.OK, """
            {"success":true,"columns":[],"rows":[
              ["SPY","Trade","alpaca","2026-12-23","jsonl","2048","120"],
              ["QQQ","HistoricalBar",null,"2026-12-22T00:00:00.0000000",null,null,"0"],
              ["IWM","Quote","polygon",null,"parquet","10","0"]],
             "rowCount":3,"truncated":true}
            """, async request =>
        {
            requested = $"{request.Method} {request.RequestUri!.AbsolutePath}";
            sent = await request.Content!.ReadAsStringAsync();
        });

        requested.Should().Be($"POST {UiApiRoutes.WorkstationDataQuery}");
        sent.Should().Contain("FROM meridian_files").And.Contain("LIMIT 10001", "the host retains every row the query produces");
        result.Error.Should().BeNull();
        result.Truncated.Should().BeTrue();
        result.Files.Should().Equal(
            new StoredFileEntry("SPY", "Trade", "alpaca", new DateOnly(2026, 12, 23), "jsonl", 2048, 120),
            new StoredFileEntry("QQQ", "HistoricalBar", "", new DateOnly(2026, 12, 22), "", null, null),
            new StoredFileEntry("IWM", "Quote", "polygon", null, "parquet", 10, null));
    }

    [Theory]
    [InlineData(StoredFileCatalogClient.MaxFiles, false)]
    [InlineData(StoredFileCatalogClient.MaxFiles + 1, true)]
    public async Task LoadAsync_SaysTheListIsCutShort_WhenTheHostHasMoreFilesThanItHolds(int stored, bool truncated)
    {
        var rows = string.Join(",", Enumerable.Repeat("""["SPY","Trade","alpaca","2026-12-23","jsonl","1","1"]""", stored));

        var result = await LoadAsync(HttpStatusCode.OK, "{\"success\":true,\"rows\":[" + rows + "],\"truncated\":false}");

        result.Files.Should().HaveCount(StoredFileCatalogClient.MaxFiles);
        result.Truncated.Should().Be(truncated);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"success":false,"error":"Query exceeded the limit.","rows":[]}""", "Query exceeded the limit.")]
    [InlineData(HttpStatusCode.OK, """{"success":true,"rows":[["SPY"]]}""", "*cannot read*")]
    [InlineData(HttpStatusCode.ServiceUnavailable, """{"detail":"The data query workbench is disabled."}""", "The data query workbench is disabled.")]
    [InlineData(HttpStatusCode.BadGateway, "<html>Bad gateway</html>", "The host did not return a file list (HTTP 502).")]
    public async Task LoadAsync_ReportsAFailure_InsteadOfAnEmptyList(HttpStatusCode status, string body, string expected)
    {
        var result = await LoadAsync(status, body);

        result.Files.Should().BeEmpty();
        result.Error.Should().NotBeNullOrWhiteSpace().And.Match(expected);
    }

    private static async Task<StoredFileCatalogResult> LoadAsync(
        HttpStatusCode status, string body, Func<HttpRequestMessage, Task>? inspect = null)
    {
        using var api = new ApiClientService(new Factory(async request =>
        {
            if (inspect is not null && request.Method == HttpMethod.Post)
                await inspect(request);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }));
        return await new StoredFileCatalogClient(api).LoadAsync();
    }

    private sealed class Factory(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(responder));
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }
}
