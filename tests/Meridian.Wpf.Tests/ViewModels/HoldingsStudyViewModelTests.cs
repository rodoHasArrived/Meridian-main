using System.Net;
using System.Net.Http;
using System.Text.Json;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

/// <summary>The scenario and the replay share their view model, so either stands for both here.</summary>
public sealed class HoldingsStudyViewModelTests
{
    private const string Account = "53bf0251-17f6-4fb7-8dbe-6fb4966e2749";
    private const string Records = "/api/portfolio/scenario/records";
    private static readonly DateTimeOffset At = new(2026, 12, 25, 9, 30, 0, TimeSpan.Zero);
    private readonly List<string> _sent = [];

    [Fact]
    public async Task Run_ShowsTheFigures_MarksEditedInputs_AndOffersToKeepThem()
    {
        using var api = Api(_ => Json(Scenario()));
        using var vm = new HoldingsScenarioViewModel(api, Account) { Price = "-30" };

        await vm.RunCommand.ExecuteAsync(null);

        _sent.Should().Equal($"POST /api/portfolio/scenario?fundAccountId={Account}");
        vm.HasResult.Should().BeTrue();
        vm.Result!.Tables.Should().NotBeEmpty();
        vm.Result.Tables[0].Table.Columns[0].BindingPath.Should().Be("Cells[0]");
        vm.Kept.CanKeep.Should().BeTrue();
        vm.IsEdited.Should().BeFalse();
        vm.Price = "-40";
        vm.IsEdited.Should().BeTrue();
    }

    [Fact]
    public async Task Run_WithUnreadableInput_SendsNothingAndDropsEarlierFigures()
    {
        using var api = Api(_ => Json(Scenario()));
        using var vm = new HoldingsScenarioViewModel(api);
        await vm.RunCommand.ExecuteAsync(null);
        vm.Price = "lots";

        await vm.RunCommand.ExecuteAsync(null);

        _sent.Should().ContainSingle();
        (vm.HasProblems, vm.HasResult, vm.Kept.CanKeep).Should().Be((true, false, false));
    }

    [Fact]
    public async Task ChangingTheAccount_DiscardsAReadInFlight_AndListsThatAccountsRecordsOnly()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var api = Api(request => request.RequestUri!.AbsolutePath == Records ? Json(List("Whole book")) : null, pending.Task);
        using var vm = new HoldingsScenarioViewModel(api);
        vm.Kept.OnShown();
        await vm.Kept.LoadCommand.ExecutionTask!;
        vm.Kept.Selected = vm.Kept.Table.Rows.Cast<object>().Single();
        vm.Kept.AskDeleteCommand.Execute(null);
        var read = vm.RunCommand.ExecuteAsync(null);

        vm.FundAccountId = Account;
        pending.SetResult(Json(Scenario()));
        await read;
        await vm.Kept.LoadCommand.ExecutionTask!;

        vm.HasResult.Should().BeFalse("those figures belong to the whole book");
        vm.Kept.Selected.Should().BeNull();
        vm.Kept.IsAskingToDelete.Should().BeFalse();
        _sent[^1].Should().Be($"GET {Records}?fundAccountId={Account}");
    }

    [Fact]
    public async Task Kept_NothingIsListedUntilShown_AndAFailedListIsNotAnEmptyOne()
    {
        using var api = Api(_ => new(HttpStatusCode.Forbidden) { Content = new StringContent("") });
        using var vm = new HoldingsScenarioViewModel(api);
        vm.FundAccountId = Account;
        _sent.Should().BeEmpty();

        vm.Kept.OnShown();
        await vm.Kept.LoadCommand.ExecutionTask!;

        vm.Kept.IsListed.Should().BeFalse();
        vm.Kept.ListError.Should().Contain("permission");
    }

    [Fact]
    public async Task Kept_KeepOpenAndDelete_AsksBeforeDeleting_AndClosesWhatItDeleted()
    {
        using var api = Api(request => request.Method == HttpMethod.Delete ? new(HttpStatusCode.NoContent)
            : request.RequestUri!.AbsolutePath == Records && request.Method == HttpMethod.Get ? Json(List("Review")) : request.RequestUri.AbsolutePath == "/api/portfolio/scenario" ? Json(Scenario()) : Json(Record("Review")));
        using var vm = new HoldingsScenarioViewModel(api);
        await vm.RunCommand.ExecuteAsync(null);
        vm.Kept.KeepCommand.CanExecute(null).Should().BeFalse("it has no name yet");
        vm.Kept.Name = "Review";

        await vm.Kept.KeepCommand.ExecuteAsync(null);
        await vm.Kept.LoadCommand.ExecutionTask!;

        vm.Kept.Opened!.Title.Should().Be("Review, as kept");
        vm.Kept.Name.Should().BeEmpty();
        vm.Kept.DeleteCommand.CanExecute(null).Should().BeFalse();
        vm.Kept.Selected = vm.Kept.Table.Rows.Cast<object>().Single();
        vm.Kept.AskDeleteCommand.Execute(null);
        vm.Kept.DeleteQuestion.Should().StartWith("Delete Review?").And.Contain("cannot be undone");
        _sent.Should().NotContain(line => line.StartsWith("DELETE"));

        var deleting = vm.Kept.DeleteCommand.ExecuteAsync(null);
        vm.Kept.IsAskingToDelete.Should().BeFalse("nothing on screen may suggest that it can still be stopped");
        await deleting;
        await vm.Kept.LoadCommand.ExecutionTask!;

        _sent.Should().ContainSingle(line => line.StartsWith("DELETE"));
        (vm.Kept.HasOpened, vm.Kept.IsAskingToDelete, vm.Kept.Error).Should().Be((false, false, ""));
    }

    [Fact]
    public async Task Kept_OnlyOneActionRunsAtATime_AndSignOutDropsItsAnswer()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var api = Api(request => request.RequestUri!.AbsolutePath == Records ? Json(List("Review")) : null, pending.Task);
        using var vm = new HoldingsScenarioViewModel(api);
        vm.Kept.OnShown();
        await vm.Kept.LoadCommand.ExecutionTask!;
        vm.Kept.Selected = vm.Kept.Table.Rows.Cast<object>().Single();
        var open = vm.Kept.OpenCommand.ExecuteAsync(null);
        vm.Kept.BusyText.Should().Be("Opening…");
        vm.Kept.CompareCommand.CanExecute(null).Should().BeFalse();
        vm.Kept.AskDeleteCommand.CanExecute(null).Should().BeFalse();

        vm.Retire();
        pending.SetResult(Json(Record("Review")));
        await open;

        (vm.Kept.HasOpened, vm.Kept.IsBusy, vm.Kept.IsListed).Should().Be((false, false, false));
        vm.RunCommand.CanExecute(null).Should().BeFalse();
        vm.Kept.LoadCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Kept_RunAgain_FillsTheInputsAndRunsOnTodaysHoldings()
    {
        using var api = Api(request => request.RequestUri!.AbsolutePath == Records ? Json(List("Review")) : Json(Scenario()));
        using var vm = new HoldingsScenarioViewModel(api);
        vm.Kept.OnShown();
        await vm.Kept.LoadCommand.ExecutionTask!;
        vm.Kept.Selected = vm.Kept.Table.Rows.Cast<object>().Single();

        vm.Kept.ReuseCommand.Execute(null);
        await vm.RunCommand.ExecutionTask!;

        vm.Price.Should().Be("-35");
        vm.HasResult.Should().BeTrue();
    }

    [Fact]
    public async Task Replay_AStretchItFound_RunsWithTheInputsThatFoundIt()
    {
        var day = new DateOnly(2020, 3, 2);
        var result = new HoldingsPeriodReplayDto(HoldingsPeriodReplayTokens.StatusReplayed, "Replayed.", "m/1", At, "USD", null, new(StretchSessions: 5), day, day.AddDays(4), 4, 0, 1m,
            new(-1m, null, -1m, null, day.AddDays(4), 1m, day, day.AddDays(4), null), null, null, [new(day, 0m, null), new(day.AddDays(4), -1m, null)], [],
            new(5, day, day.AddDays(90), 60, [new(day, day.AddDays(4), -1m, null, null, "AAA", -1m), new(day.AddDays(30), day.AddDays(34), -0.5m, null, null, "AAA", -0.5m)], null), [], [], [], null);
        using var api = Api(_ => Json(result));
        using var vm = new HoldingsPeriodReplayViewModel(api) { Stretch = "5", Trades = "AAA 1" };
        await vm.RunCommand.ExecuteAsync(null);
        vm.Result!.HasPath.Should().BeTrue();
        vm.Trades = "AAA 999";

        await vm.ReplayStretchCommand.ExecuteAsync(vm.OtherStretches.Single());

        (vm.From, vm.To, vm.HasDates, vm.Trades).Should().Be(("2020-04-01", "2020-04-05", true, "AAA 1"));
        vm.Period = "covid";
        (vm.IsKnownPeriod, vm.From).Should().Be((true, "2020-02-19"));
    }

    [Fact]
    public async Task Replay_AProviderInForce_IsShownEvenWhenTheRunFails()
    {
        using var api = Api(_ => new((HttpStatusCode)429) { Content = new StringContent("") });
        using var vm = new HoldingsPeriodReplayViewModel(api) { BarSource = "polygon" };

        await vm.RunCommand.ExecuteAsync(null);

        vm.Error.Should().Contain("Too many requests");
        (vm.HasSourceChoice, vm.BarSource).Should().Be((true, "polygon"));
        vm.Sources.Should().Equal("", "polygon");
    }

    [Fact]
    public async Task Kept_ComingBackToThePanel_ListsAgain_AndATimeoutChangeDropsNoAnswer()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var api = Api(request => request.RequestUri!.AbsolutePath == Records ? Json(List("Review")) : null, pending.Task);
        using var vm = new HoldingsScenarioViewModel(api);
        vm.Kept.OnShown();
        await vm.Kept.LoadCommand.ExecutionTask!;
        vm.Kept.OnShown();
        await vm.Kept.LoadCommand.ExecutionTask!;
        _sent.Should().HaveCount(2);

        vm.Kept.Selected = vm.Kept.Table.Rows.Cast<object>().Single();
        var open = vm.Kept.OpenCommand.ExecuteAsync(null);
        api.Configure(api.Configuration.BaseUrl, timeoutSeconds: 77);
        pending.SetResult(Json(Record("Review")));
        await open;

        vm.Kept.HasOpened.Should().BeTrue();
    }

    private static HoldingsScenarioDto Scenario() => new(
        HoldingsScenarioTokens.StatusEvaluated, "Evaluated.", "m/1", At, "USD", 10_000m, new(-30m), At, At, 1m, new(-3_000m, -0.3m, -3_000m, 0m, 0m, 0m, 0m, -3_000m), null, null, [], null, null, null, [], [], [], null);

    private static HoldingsScenarioRecordDto Record(string name) => new("0123456789abcdef0123456789abcdef", name, null, At, "ops", HoldingsScenarioRecordTokens.SourcePaper, Scenario(), "d");

    private static HoldingsScenarioRecordListDto List(string name) =>
        new([new("0123456789abcdef0123456789abcdef", name, null, At, "ops", HoldingsScenarioRecordTokens.SourcePaper, new(-35m), "USD", -3_500m, null, 0)], 0, 0);

    private static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload, JsonSerializerOptions.Web)) };

    /// <param name="answer">The answer to a request, or null for one that waits for <paramref name="pending"/>.</param>
    private ApiClientService Api(Func<HttpRequestMessage, HttpResponseMessage?> answer, Task<HttpResponseMessage>? pending = null) => new(new StubFactory(request =>
    {
        lock (_sent)
            _sent.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
        return answer(request) is { } ready ? Task.FromResult(ready) : pending!;
    }));

    private sealed class StubFactory(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(handle));
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request);
    }
}
