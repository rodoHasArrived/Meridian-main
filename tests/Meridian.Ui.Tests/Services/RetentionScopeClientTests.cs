using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrity;
using Meridian.Ui.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Tests.Services;

public sealed class RetentionScopeClientTests : IDisposable
{
    private const string Content = "123.45670001";
    private const string Relative = "SPY_Trade_2020-01-01.jsonl";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("meridian-retention-scope-");
    private readonly Host _host = new();
    private readonly ApiClientService _api;
    private readonly RetentionScopeClient _client;
    private readonly RetentionDryRunResult _preview = new();
    private readonly RetentionAuditReport _report = new();
    private readonly HashSet<string> _holds = new();

    public RetentionScopeClientTests()
    {
        _api = new ApiClientService(_host);
        _client = new RetentionScopeClient(_api);
        var file = Path.Combine(_root.FullName, Relative);
        File.WriteAllText(file, Content);
        _preview.FilesToDelete.Add(new FileToDelete
        {
            Path = file,
            Symbol = "SPY",
            DataType = "Tick",
            Size = new FileInfo(file).Length,
            LastModified = File.GetLastWriteTimeUtc(file)
        });
    }

    public void Dispose()
    {
        _api.Dispose();
        _host.Dispose();
        _root.Delete(recursive: true);
    }

    [Fact]
    public void ScopeTransport_UsesLoginCookiesWithoutRedirectsOrProxy()
    {
        using var services = new ServiceCollection().AddDesktopHttpClients().BuildServiceProvider();
        var handler = services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(HttpClientNames.RetentionScope);
        while (handler is DelegatingHandler wrapper)
            handler = wrapper.InnerHandler!;
        var primary = handler.Should().BeOfType<HttpClientHandler>().Which;
        primary.AllowAutoRedirect.Should().BeFalse("307 and 308 responses would otherwise forward the POST body");
        primary.UseProxy.Should().BeFalse();
        primary.UseCookies.Should().BeTrue();
        primary.CookieContainer.Should().BeSameAs(ApiClientSession.Cookies);
        primary.ServerCertificateCustomValidationCallback.Should().BeNull();
    }

    [Fact]
    public async Task ConfirmedScope_ResendsExactRootBytesAndToken_AndRecordsOnlyHostConfirmedDeletion()
    {
        await PreviewAsync();
        _preview.HasHostPreview.Should().BeTrue();
        _host.Preview!.RootPath.Should().Be(_root.FullName);
        _host.Preview.Files.Should().ContainSingle().Which.Should().Be(
            new RetentionScopeFile(Relative, Content.Length, Sha256Digest.ComputeUtf8(Content), "SPY", "Tick"));
        _host.Preview.PreviewToken.Should().BeNull();
        _host.Execution.Should().BeNull();

        await ExecuteAsync();
        _host.Execution.Should().BeEquivalentTo(_host.Preview with { PreviewToken = "reviewed" });
        _report.Status.Should().Be(CleanupStatus.Success);
        _report.HostReceiptId.Should().Be("receipt-1");
        _report.ActualBytesDeleted.Should().Be(Content.Length);
        _report.DeletedFiles.Should().ContainSingle().Which.Symbol.Should().Be("SPY");
        File.ReadAllText(_preview.FilesToDelete.Single().Path).Should().Be(Content, "the client never unlinks data");
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteAsync());
        _host.Requests.Should().Be(2);
        _host.ScopeClients.Should().Be(2);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(400)]
    [InlineData(409)]
    [InlineData(503)]
    public async Task RejectedPreview_CannotExecute(int status)
    {
        _host.Status = (HttpStatusCode)status;
        await PreviewAsync();
        _preview.HasHostPreview.Should().BeFalse();
        _preview.CleanupBlockedReason.Should().NotBeNullOrEmpty();
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteAsync());
        _host.Requests.Should().Be(1);
    }

    [Fact]
    public async Task RemoteEndpoint_ReceivesNoLocalPathsOrDigests()
    {
        _api.Configure("https://remote.example.invalid");
        await PreviewAsync();
        _preview.HasHostPreview.Should().BeFalse();
        _host.Requests.Should().Be(0);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("hold")]
    [InlineData("policy")]
    [InlineData("content")]
    [InlineData("server")]
    [InlineData("symbol")]
    public async Task ChangedSelectionOrAuthority_RequiresFreshReviewWithoutPosting(string change)
    {
        await PreviewAsync();
        var file = _preview.FilesToDelete.Single();
        var root = _root.FullName;
        switch (change)
        {
            case "root":
                root = Path.Combine(root, "other");
                break;
            case "hold":
                _holds.Add("SPY");
                break;
            case "policy":
                _preview.PolicyApplied.TickDataDays++;
                break;
            case "content":
                File.WriteAllText(file.Path, "123.45670002");
                File.SetLastWriteTimeUtc(file.Path, file.LastModified);
                break;
            case "server":
                _api.Configure("http://localhost:9898");
                break;
            case "symbol":
                file.Symbol = "QQQ";
                break;
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteAsync(root));
        _host.Requests.Should().Be(1);
        _report.DeletedFiles.Should().BeEmpty();
    }

    [Fact]
    public async Task MixedSelection_ReassessesOnlyTheEligibleSubset_AndNeverSubstitutesAnotherFile()
    {
        var protectedFile = Path.Combine(_root.FullName, "IWM_Trade_2020-01-01.jsonl");
        File.WriteAllText(protectedFile, Content);
        _preview.FilesToDelete.Add(new FileToDelete
        {
            Path = protectedFile,
            Symbol = "IWM",
            DataType = "Tick",
            Size = Content.Length,
            LastModified = File.GetLastWriteTimeUtc(protectedFile)
        });

        await PreviewAsync();
        _host.Requests.Should().Be(2);
        _host.Execution.Should().BeNull();
        _preview.HasHostPreview.Should().BeTrue();
        _preview.FilesToDelete.Should().ContainSingle().Which.Symbol.Should().Be("SPY");
        _preview.SkippedFiles.Should().ContainSingle().Which.Path.Should().Be(protectedFile);
        _preview.TotalBytesToDelete.Should().Be(Content.Length);
        _preview.BySymbol.Keys.Should().Equal("SPY");

        await ExecuteAsync();
        _host.Execution!.Files.Should().ContainSingle().Which.RelativePath.Should().Be(Relative);
        File.ReadAllText(protectedFile).Should().Be(Content);
    }

    [Fact]
    public async Task ProtectedPortfolioPath_IsRejectedBeforeAnyDisclosureToHost()
    {
        var file = _preview.FilesToDelete.Single();
        var folder = _root.CreateSubdirectory("portfolios");
        var destination = Path.Combine(folder.FullName, Relative);
        File.Move(file.Path, destination);
        file.Path = destination;
        await Assert.ThrowsAsync<InvalidOperationException>(() => PreviewAsync());
        _host.Requests.Should().Be(0);
    }

    [Fact]
    public async Task ProtectedSelection_WithNoToken_StaysInPlanning()
    {
        _host.Block = true;
        await PreviewAsync();
        _preview.HasHostPreview.Should().BeFalse();
        _preview.CleanupBlockedReason.Should().Contain("protected by research");
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteAsync());
        _host.Execution.Should().BeNull();
    }

    [Theory]
    [InlineData("Deleted", CleanupStatus.PartialSuccess, 1)]
    [InlineData("Skipped", CleanupStatus.Failed, 0)]
    public async Task IncompleteEvidence_AlwaysSurfacesWarningAndReceipt(string outcome, CleanupStatus status, int deleted)
    {
        await PreviewAsync();
        _host.Outcome = outcome;
        _host.Warning = "The disposition outcome could not be retained.";
        await ExecuteAsync();
        _report.Status.Should().Be(status);
        _report.HostReceiptId.Should().Be("receipt-1");
        _report.Errors.Should().Contain(_host.Warning);
        _report.DeletedFiles.Should().HaveCount(deleted);
    }

    [Fact]
    public async Task MismatchedPathInExecutionResponse_IsUnknownAndCannotBeRetried()
    {
        await PreviewAsync();
        _host.Path = "unexpected.jsonl";
        await Assert.ThrowsAsync<InvalidDataException>(() => ExecuteAsync());
        _report.DeletedFiles.Should().BeEmpty();
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteAsync());
        _host.Requests.Should().Be(2);
    }

    [Fact]
    public async Task CancellationConsumesTheToken()
    {
        await PreviewAsync();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _client.ExecuteAsync(_preview, _report, _holds, _root.FullName, cancelled.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteAsync());
        _host.Requests.Should().Be(1);
    }

    private Task PreviewAsync() => _client.PreviewAsync(_preview, _root.FullName);
    private Task ExecuteAsync(string? root = null) => _client.ExecuteAsync(_preview, _report, _holds, root ?? _root.FullName);

    private sealed class Host : HttpMessageHandler, IHttpClientFactory
    {
        public int Requests { get; private set; }
        public bool Block { get; set; }
        public string? Warning { get; set; }
        public string Outcome { get; set; } = "Deleted";
        public string Path { get; set; } = Relative;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public RetentionScopeRequest? Preview { get; private set; }
        public RetentionScopeRequest? Execution { get; private set; }
        public int ScopeClients { get; private set; }
        public HttpClient CreateClient(string name)
        {
            if (name == HttpClientNames.RetentionScope)
                ScopeClients++;
            return new(this, disposeHandler: false);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var scope = await request.Content!.ReadFromJsonAsync<RetentionScopeRequest>(cancellationToken);
            var result = request.RequestUri!.AbsolutePath switch
            {
                UiApiRoutes.StorageLifecycleScopePreview => PreviewResult(scope!),
                UiApiRoutes.StorageLifecycleScopeExecute => ExecutionResult(scope!),
                _ => throw new InvalidOperationException("Unexpected route.")
            };
            return new HttpResponseMessage(Status) { Content = JsonContent.Create(result) };
        }

        private RetentionScopeResponse PreviewResult(RetentionScopeRequest scope)
        {
            Preview = scope;
            if (scope.Files.Count == 2)
                return new(null, null,
                    [new(scope.Files[1].RelativePath, "Skipped", "protected by research"), new(Path, "Eligible", null)]);
            return Block
                ? new(null, null, [new(Path, "Skipped", "protected by research")])
                : new("reviewed", null, [new(Path, "Eligible", null)]);
        }

        private RetentionScopeResponse ExecutionResult(RetentionScopeRequest scope)
        {
            Execution = scope;
            return new(null, "receipt-1", [new(Path, Outcome, null)], Warning);
        }
    }
}
