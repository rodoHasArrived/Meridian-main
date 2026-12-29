#if WINDOWS
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using Meridian.Execution.Services;
using Meridian.Ui.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class PaperSessionTcaViewModelTests
{
    [Fact]
    public async Task Review_ReadsSessionTcaRouteAndBuildsView()
    {
        string? requested = null;
        using var api = new ApiClientService(new StubFactory(request =>
        {
            requested = request.RequestUri!.AbsolutePath;
            return Task.FromResult(Json(Report("paper-1", totalFills: 2)));
        }));
        var vm = new PaperSessionTcaViewModel(api);
        vm.ReviewCommand.CanExecute(null).Should().BeFalse("no session is selected");
        vm.ReviewButtonText.Should().Be("Review transaction costs");

        vm.SessionId = "paper-1";
        await vm.ReviewCommand.ExecuteAsync(null);

        requested.Should().Be("/api/execution/sessions/paper-1/tca");
        vm.View.Should().NotBeNull();
        vm.View!.CostRows[0].Value.Should().Be("2.00 bps");
        vm.ReportVisibility.Should().Be(Visibility.Visible);
        vm.EmptyVisibility.Should().Be(Visibility.Collapsed);
        vm.ErrorVisibility.Should().Be(Visibility.Collapsed);
        vm.Status.Should().BeEmpty();
        vm.ReviewButtonText.Should().Be("Refresh transaction costs");
    }

    [Fact]
    public async Task Review_EmptyTape_ShowsEmptyStateNotFigures()
    {
        using var api = new ApiClientService(new StubFactory(_ => Task.FromResult(Json(Report("paper-1", totalFills: 0)))));
        var vm = new PaperSessionTcaViewModel(api) { SessionId = "paper-1" };

        await vm.ReviewCommand.ExecuteAsync(null);

        vm.View!.IsEmpty.Should().BeTrue();
        vm.EmptyVisibility.Should().Be(Visibility.Visible);
        vm.ReportVisibility.Should().Be(Visibility.Collapsed);
    }

    [Fact]
    public async Task Review_NotFound_SaysNotAvailableWithoutZeroOutput()
    {
        using var api = new ApiClientService(new StubFactory(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var vm = new PaperSessionTcaViewModel(api) { SessionId = "paper-1" };

        await vm.ReviewCommand.ExecuteAsync(null);

        vm.View.Should().BeNull();
        vm.Status.Should().Be(PaperSessionTcaPresentationBuilder.MissingText);
        vm.ReportVisibility.Should().Be(Visibility.Collapsed);
        vm.ErrorVisibility.Should().Be(Visibility.Collapsed);
    }

    [Fact]
    public async Task Review_ReportForAnotherSession_IsRefused()
    {
        using var api = new ApiClientService(new StubFactory(_ => Task.FromResult(Json(Report("paper-2", totalFills: 2)))));
        var vm = new PaperSessionTcaViewModel(api) { SessionId = "paper-1" };

        await vm.ReviewCommand.ExecuteAsync(null);

        vm.View.Should().BeNull();
        vm.Error.Should().Be("The transaction cost report belongs to another paper session.");
        vm.ErrorVisibility.Should().Be(Visibility.Visible);
    }

    [Fact]
    public async Task Review_ServerFailure_IsAnErrorNotZeroCost()
    {
        using var api = new ApiClientService(new StubFactory(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))));
        var vm = new PaperSessionTcaViewModel(api) { SessionId = "paper-1" };

        await vm.ReviewCommand.ExecuteAsync(null);

        vm.View.Should().BeNull();
        vm.Error.Should().Be("The transaction cost analysis could not be read.");
    }

    [Fact]
    public async Task ReconciliationSessionChange_ClearsTransactionCosts()
    {
        using var api = new ApiClientService(new StubFactory(_ => Task.FromResult(Json(Report("paper-1", totalFills: 2)))));
        var reconciliation = new PaperSessionReconciliationViewModel(api);
        var session = new PaperSessionSummaryDto("paper-1", "strat-1", "Momentum", 100_000m, DateTimeOffset.UnixEpoch, null, true);

        reconciliation.Session = session;
        reconciliation.Tca.SessionId.Should().Be("paper-1");
        await reconciliation.Tca.ReviewCommand.ExecuteAsync(null);
        reconciliation.Tca.View.Should().NotBeNull();

        reconciliation.Session = null;
        reconciliation.Tca.SessionId.Should().BeNull();
        reconciliation.Tca.View.Should().BeNull();
        reconciliation.Tca.ReviewCommand.CanExecute(null).Should().BeFalse();
    }

    private static SessionTcaReport Report(string sessionId, int totalFills)
        => new(
            sessionId,
            "strat-1",
            DateTimeOffset.UnixEpoch,
            new SessionTcaCostSummary(totalFills, 10_000m, 0m, 10_000m, 2.0, totalFills, totalFills, 0)
            {
                CommissionCoverage = new SessionCommissionCoverage(totalFills, totalFills > 0 ? 10_000m : 0m, totalFills * 1m)
            },
            [],
            [],
            SessionTcaExecutionQuality.Empty);

    private static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload, JsonSerializerOptions.Web))
    };

    private sealed class StubFactory(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(handle));
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handle(request);
    }
}
#endif
