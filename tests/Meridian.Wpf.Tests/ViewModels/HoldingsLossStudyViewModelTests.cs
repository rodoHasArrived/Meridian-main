#if WINDOWS
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Meridian.Contracts.Workstation;
using Meridian.QuantScript.Plotting;
using Meridian.Ui.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class HoldingsLossStudyViewModelTests
{
    private const string Account = "53bf0251-17f6-4fb7-8dbe-6fb4966e2749";

    [Fact]
    public async Task Study_PostsTheInputsForTheAccountAndShowsTheFigures()
    {
        string? requested = null;
        HoldingsLossStudyRequest? sent = null;
        using var api = Api(async request =>
        {
            requested = request.RequestUri!.PathAndQuery;
            sent = JsonSerializer.Deserialize<HoldingsLossStudyRequest>(await request.Content!.ReadAsStringAsync(), JsonSerializerOptions.Web);
            return Json(Study(proposed: true));
        });
        using var vm = new HoldingsLossStudyViewModel(api, Account) { Trades = "AAPL -5" };

        await vm.StudyCommand.ExecuteAsync(null);

        requested.Should().Be($"/api/portfolio/loss-study?fundAccountId={Account}");
        sent!.Trades.Should().ContainSingle().Which.Should().Be(new HoldingsLossTradeDto("AAPL", -5m));
        vm.HasFigures.Should().BeTrue();
        vm.MeasuresTable.Columns.Should().HaveCount(4, "a study with trades shows the change");
        vm.DailyChangePlot!.Type.Should().Be(PlotType.MultiLine);
        vm.IsEdited.Should().BeFalse();

        vm.Sessions = "500";
        vm.IsEdited.Should().BeTrue("the figures on screen are from the previous inputs");
    }

    [Fact]
    public async Task Study_WithAnUnreadableTrade_SendsNothing()
    {
        var requests = 0;
        using var api = Api(_ => { requests++; return Task.FromResult(Json(Study())); });
        using var vm = new HoldingsLossStudyViewModel(api) { Trades = "sell everything now" };

        await vm.StudyCommand.ExecuteAsync(null);

        requests.Should().Be(0);
        vm.HasProblems.Should().BeTrue();
        vm.HasView.Should().BeFalse();
    }

    [Fact]
    public async Task Study_RefusedByTheHost_ShowsTheReasonAndDropsEarlierFigures()
    {
        var responses = new Queue<HttpResponseMessage>([
            Json(Study()),
            new(HttpStatusCode.Conflict) { Content = new StringContent("""{"detail":"There are no holdings to study."}""") }
        ]);
        using var api = Api(_ => Task.FromResult(responses.Dequeue()));
        using var vm = new HoldingsLossStudyViewModel(api);
        await vm.StudyCommand.ExecuteAsync(null);
        vm.HasView.Should().BeTrue();

        await vm.StudyCommand.ExecuteAsync(null);

        vm.HasView.Should().BeFalse();
        vm.Error.Should().Be("There are no holdings to study.");
    }

    [Fact]
    public async Task ChangingTheAccount_ClearsFiguresAndDiscardsAReadInFlight()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var api = Api(_ => pending.Task);
        using var vm = new HoldingsLossStudyViewModel(api);
        var read = vm.StudyCommand.ExecuteAsync(null);

        vm.FundAccountId = Account;
        pending.SetResult(Json(Study()));
        await read;

        vm.HasView.Should().BeFalse("those figures belong to the whole book");
        vm.ScopeText.Should().Contain("account selected");
    }

    [Fact]
    public async Task Retiring_ClearsFiguresAndRefusesFurtherStudies()
    {
        using var api = Api(_ => Task.FromResult(Json(Study())));
        using var vm = new HoldingsLossStudyViewModel(api);
        await vm.StudyCommand.ExecuteAsync(null);

        vm.Retire();

        vm.HasView.Should().BeFalse();
        vm.StudyCommand.CanExecute(null).Should().BeFalse();
    }

    private static HoldingsLossStudyDto Study(bool proposed = false)
    {
        var measure = new HoldingsLossMeasureDto(300, 400, 0.01, 600, new DateOnly(2026, 3, 9), 5_000);
        double? after = proposed ? -300 : null;
        return new HoldingsLossStudyDto(
            HoldingsLossStudyTokens.StatusStudied, "Studied.", DateTimeOffset.UnixEpoch, "USD", 40_000m, 250, 0.95m,
            HoldingsLossStudyTokens.BasisAdjusted, 1, new DateOnly(2026, 3, 9), new DateOnly(2026, 3, 10), 250, 0, 12.5,
            HoldingsLossStudyTokens.ReadingMeasured, measure, proposed ? measure : null, null, [], [],
            [new(new DateOnly(2026, 3, 9), -600, after), new(new DateOnly(2026, 3, 10), 20, after)],
            null, [], [], null);
    }

    [Fact]
    public async Task Study_DistributionIsScopedToTheCurrentRead()
    {
        var study = Study(proposed: true);
        var shape = new HoldingsLossShapeDto(new(0, null), new(0, null), new(null, "Zero variance"), new(null, "Zero variance"));
        var distribution = new HoldingsLossDistributionDto("distribution/1", "Equal sessions, population moments (N)", 250, study.From!.Value,
            study.To!.Value, "USD", 1, 0, shape, shape, shape, null);
        using var api = Api(_ => Task.FromResult(Json(study with { Distribution = distribution })));
        using var vm = new HoldingsLossStudyViewModel(api);
        await vm.StudyCommand.ExecuteAsync(null);
        vm.HasDistribution.Should().BeTrue();
        vm.DistributionTable.Columns.Should().HaveCount(4);
        vm.View!.DistributionRows[2].Now.Should().Be("Zero variance");
        vm.FundAccountId = Account;
        vm.HasDistribution.Should().BeFalse();
    }

    private static ApiClientService Api(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) => new(new StubFactory(handle));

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
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request);
    }
}
#endif
