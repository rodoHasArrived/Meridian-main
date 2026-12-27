using System.Net;
using System.Text;
using System.Text.Json;
using Meridian.Ui.Services;

namespace Meridian.Ui.Tests.Services;

/// <summary>
/// Desktop diagnostic-bundle workflow: generate on the host, download, save locally, and report
/// the stage that stopped a partial export instead of claiming a bundle exists.
/// </summary>
public sealed class DiagnosticBundleApiClientTests : IDisposable
{
    private const string BundleId = "diag_20261207_080000_0123456789abcdef012";
    private readonly string _saveDirectory = Path.Combine(Path.GetTempPath(), $"meridian-bundle-client-{Guid.NewGuid():N}");

    [Fact]
    public async Task ExportPostsTheChosenContentsDownloadsTheArchiveAndSavesIt()
    {
        var zipBytes = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x01, 0x02 };
        using var api = new ApiClientService(new Factory(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/api/diagnostics/bundle", request.RequestUri!.AbsolutePath);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Assert.False(body.RootElement.GetProperty("includeEnvironmentVariables").GetBoolean());
                Assert.Equal(7, body.RootElement.GetProperty("logDays").GetInt32());
                return await Json(HttpStatusCode.Created, ReceiptJson());
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"/api/diagnostics/bundles/{BundleId}/download", request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
        }));

        var outcome = await new DiagnosticBundleApiClient(api).ExportAsync(
            new DiagnosticBundleRequest(IncludeEnvironmentVariables: false, LogDays: 7),
            _saveDirectory);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(DiagnosticBundleExportStage.Completed, outcome.Stage);
        Assert.Equal(Path.Combine(_saveDirectory, $"{BundleId}.zip"), outcome.SavedPath);
        Assert.Equal(zipBytes, await File.ReadAllBytesAsync(outcome.SavedPath!));
        Assert.Equal(new[] { "manifest.json", "system-info.txt" }, outcome.FilesIncluded);
        Assert.Contains("secrets redacted", outcome.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "View Diagnostics permission")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "not available on this host")]
    [InlineData(HttpStatusCode.MethodNotAllowed, "HTTP 405")]
    public async Task ExportStopsAtGenerationAndSavesNothingWhenTheHostRefuses(HttpStatusCode status, string expected)
    {
        var downloadAttempted = false;
        using var api = new ApiClientService(new Factory((request, _) =>
        {
            downloadAttempted |= request.Method == HttpMethod.Get;
            return Json(status, """{"error":"refused"}""");
        }));

        var outcome = await new DiagnosticBundleApiClient(api).ExportAsync(new DiagnosticBundleRequest(), _saveDirectory);

        Assert.False(outcome.Success);
        Assert.Equal(DiagnosticBundleExportStage.Generate, outcome.Stage);
        Assert.Contains(expected, outcome.Message, StringComparison.Ordinal);
        Assert.Null(outcome.SavedPath);
        Assert.False(downloadAttempted);
        Assert.False(Directory.Exists(_saveDirectory));
    }

    [Fact]
    public async Task ExportNamesTheGeneratedBundleWhenOnlyTheDownloadFails()
    {
        using var api = new ApiClientService(new Factory((request, _) => request.Method == HttpMethod.Post
            ? Json(HttpStatusCode.Created, ReceiptJson())
            : Json(HttpStatusCode.NotFound, """{"title":"gone"}""")));

        var outcome = await new DiagnosticBundleApiClient(api).ExportAsync(new DiagnosticBundleRequest(), _saveDirectory);

        Assert.False(outcome.Success);
        Assert.Equal(DiagnosticBundleExportStage.Download, outcome.Stage);
        Assert.Contains(BundleId, outcome.Message, StringComparison.Ordinal);
        Assert.Contains("no longer retained", outcome.Message, StringComparison.Ordinal);
        Assert.NotNull(outcome.Receipt);
    }

    [Fact]
    public async Task ExportNeverWritesOutsideTheSaveFolderWhateverFileNameTheHostReturns()
    {
        var receipt = ReceiptJson().Replace($"\"fileName\":\"{BundleId}.zip\"", "\"fileName\":\"../../escape.zip\"", StringComparison.Ordinal);
        using var api = new ApiClientService(new Factory((request, _) => request.Method == HttpMethod.Post
            ? Json(HttpStatusCode.Created, receipt)
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) })));

        var outcome = await new DiagnosticBundleApiClient(api).ExportAsync(new DiagnosticBundleRequest(), _saveDirectory);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(_saveDirectory, Path.GetDirectoryName(outcome.SavedPath));
    }

    [Fact]
    public void DownloadRouteEscapesTheBundleIdentifier()
    {
        Assert.Equal("/api/diagnostics/bundles/a%2Fb/download", DiagnosticBundleApiClient.BuildDownloadRoute("a/b"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_saveDirectory))
            Directory.Delete(_saveDirectory, recursive: true);
    }

    private static string ReceiptJson() => $$"""
        {"success":true,"bundleId":"{{BundleId}}","fileName":"{{BundleId}}.zip","sizeBytes":6,
         "generatedAtUtc":"2026-12-07T08:00:00+00:00","filesIncluded":["manifest.json","system-info.txt"],
         "redactionApplied":true,"downloadUrl":"/api/diagnostics/bundles/{{BundleId}}/download","message":"ok"}
        """;

    private static Task<HttpResponseMessage> Json(HttpStatusCode status, string body)
        => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

    private sealed class Factory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(responder));
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }
}
