using System.Net;
using System.Net.Http;
using System.Text.Json;
using Meridian.Ui.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class AggregatePortfolioViewModelTests
{
    [Fact]
    public void BuildPositionsEmptyState_WhenRefreshing_ShowsLoadingGuidance()
    {
        var state = AggregatePortfolioViewModel.BuildPositionsEmptyState(
            isRefreshing: true,
            hasLoadedPortfolioSnapshot: false,
            hasLoadError: false,
            positionCount: 0);

        state.IsVisible.Should().BeTrue();
        state.Title.Should().Be("Loading aggregate portfolio");
        state.Detail.Should().Contain("cross-strategy exposure");
    }

    [Fact]
    public void BuildPositionsEmptyState_WhenSnapshotUnavailable_ShowsRecoveryGuidance()
    {
        var state = AggregatePortfolioViewModel.BuildPositionsEmptyState(
            isRefreshing: false,
            hasLoadedPortfolioSnapshot: false,
            hasLoadError: true,
            positionCount: 0);

        state.IsVisible.Should().BeTrue();
        state.Title.Should().Be("Aggregate portfolio unavailable");
        state.Detail.Should().Contain("local workstation service");
    }

    [Fact]
    public void BuildPositionsEmptyState_BeforeFirstLoad_ShowsPendingSnapshotGuidance()
    {
        var state = AggregatePortfolioViewModel.BuildPositionsEmptyState(
            isRefreshing: false,
            hasLoadedPortfolioSnapshot: false,
            hasLoadError: false,
            positionCount: 0);

        state.IsVisible.Should().BeTrue();
        state.Title.Should().Be("Waiting for aggregate portfolio");
        state.Detail.Should().Contain("local workstation service");
    }

    [Fact]
    public void BuildPositionsEmptyState_WhenSnapshotLoadedWithoutRows_ShowsNoPositionsGuidance()
    {
        var state = AggregatePortfolioViewModel.BuildPositionsEmptyState(
            isRefreshing: false,
            hasLoadedPortfolioSnapshot: true,
            hasLoadError: false,
            positionCount: 0);

        state.IsVisible.Should().BeTrue();
        state.Title.Should().Be("No netted positions yet");
        state.Detail.Should().Contain("cross-strategy position rows");
    }

    [Fact]
    public void BuildPositionsEmptyState_WhenPositionsExist_HidesEmptyState()
    {
        var state = AggregatePortfolioViewModel.BuildPositionsEmptyState(
            isRefreshing: false,
            hasLoadedPortfolioSnapshot: true,
            hasLoadError: false,
            positionCount: 4);

        state.IsVisible.Should().BeFalse();
        state.Title.Should().BeEmpty();
        state.Detail.Should().BeEmpty();
    }

    [Fact]
    public async Task Refresh_PreservesSelectionBySymbolAndNeverRedirectsAnActionOnRemoval()
    {
        var symbols = new[] { "ABC", "XYZ" };
        using var api = new ApiClientService(new Factory(_ => Task.FromResult(Snapshot(symbols))));
        using var vm = new AggregatePortfolioViewModel(api);

        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectedPosition = vm.Positions[1];
        var selected = vm.SelectedPosition;
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectedPosition.Should().BeSameAs(selected);

        symbols = ["xyz", "ABC"];
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectedPosition.Should().BeSameAs(vm.Positions[0]);
        vm.SelectedPositionInspector.Title.Should().Be("xyz");

        symbols = ["ABC"];
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectedPosition.Should().BeNull();
        vm.OpenSelectedSecurityCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Refresh_PartialThenDenied_ClearsPreviousCostsThenAllPositionsAndActions()
    {
        var responses = new Queue<HttpResponseMessage>([
            Snapshot(["ABC"]),
            new(HttpStatusCode.OK) { Content = new StringContent("""{"positions":[{"symbol":"ABC","totalQuantity":1}]}""") },
            new(HttpStatusCode.Forbidden)
        ]);
        using var api = new ApiClientService(new Factory(_ => Task.FromResult(responses.Dequeue())));
        using var vm = new AggregatePortfolioViewModel(api);

        await vm.RefreshCommand.ExecuteAsync(null);
        vm.Exposure.GrossCostText.Should().Be("CAD 10");
        vm.SelectedPosition!.AverageCostText.Should().Be("CAD 10");
        vm.SelectedPosition.RecordedPnlText.Should().Contain("currency unknown");

        await vm.RefreshCommand.ExecuteAsync(null);
        vm.Exposure.GrossCostText.Should().Be("Unavailable");
        vm.Exposure.NetCostText.Should().Be("Unavailable");
        vm.Exposure.CalculatedAtText.Should().Be("Unavailable");
        vm.Exposure.Top5Concentrations.Should().BeEmpty();
        vm.SelectedPosition!.TotalQuantity.Should().Be(1m);
        vm.SelectedPosition.AverageCostText.Should().Be("Unavailable");
        vm.SelectedPosition.ContributingRunsText.Should().Be("Unknown");

        await vm.RefreshCommand.ExecuteAsync(null);
        vm.Positions.Should().BeEmpty();
        vm.SelectedPosition.Should().BeNull();
        vm.CanOpenSelectedSecurity.Should().BeFalse();
        vm.PositionsEmptyStateDetail.Should().Contain("Access denied");
    }

    [Fact]
    public async Task ChangingService_ClearsPreviouslyDisplayedRowsBeforeTheNextPoll()
    {
        using var api = new ApiClientService(new Factory(_ => Task.FromResult(Snapshot(["ABC"]))));
        using var vm = new AggregatePortfolioViewModel(api);
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectedPosition.Should().NotBeNull();

        api.Configure("https://changed.example");

        vm.Exposure.GrossCostText.Should().Be("Unavailable");
        vm.Positions.Should().BeEmpty();
        vm.SelectedPosition.Should().BeNull();
        vm.PositionsEmptyStateDetail.Should().Contain("Service changed");
    }

    [Fact]
    public async Task SignOut_ClearsFinancialRowsAndRetiresThePollBeforePageUnload()
    {
        var auth = global::Meridian.Wpf.Tests.Services.DesktopAuthenticationSessionTests.CreateSession("Development");
        var requests = 0;
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var api = new ApiClientService(new Factory(_ =>
            ++requests == 1 ? Task.FromResult(Snapshot(["ABC"])) : pending.Task));
        using var vm = new AggregatePortfolioViewModel(api, auth);
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectedPosition.Should().NotBeNull();
        var poll = vm.RefreshCommand.ExecuteAsync(null);

        auth.SignOut();
        if (System.Windows.Application.Current?.Dispatcher is { } dispatcher)
            await dispatcher.InvokeAsync(() => { });
        vm.Positions.Should().BeEmpty();
        vm.SelectedPosition.Should().BeNull();
        vm.CanRefreshPortfolio.Should().BeFalse();
        pending.SetResult(Snapshot(["XYZ"]));
        await poll;
        await vm.RefreshCommand.ExecuteAsync(null);

        requests.Should().Be(2);
        vm.Exposure.GrossCostText.Should().Be("Unavailable");
        vm.Positions.Should().BeEmpty();
        vm.PositionsEmptyStateDetail.Should().Contain("Signed out");
    }

    [Fact]
    public async Task Refresh_WhileInFlight_SkipsOverlappingRequestsAndDiscardsResponsesAfterDisposal()
    {
        var requests = 0;
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var api = new ApiClientService(new Factory(_ =>
        {
            requests++;
            return pending.Task;
        }));
        using var vm = new AggregatePortfolioViewModel(api);
        var first = vm.RefreshCommand.ExecuteAsync(null);
        vm.CanRefreshPortfolio.Should().BeFalse();
        await vm.RefreshCommand.ExecuteAsync(null);
        requests.Should().Be(1);

        vm.Dispose();
        pending.SetResult(Snapshot(["ABC"]));
        await first;
        vm.Positions.Should().BeEmpty();
        vm.Exposure.GrossCostText.Should().Be("Unavailable");
        vm.CanRefreshPortfolio.Should().BeFalse();
    }

    [Fact]
    public void AggregatePortfolioPageSource_UsesDenseTableInspectorAndSelectionAwareActions()
    {
        var xaml = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(@"src\Meridian.Wpf\Views\AggregatePortfolioPage.xaml"));
        var viewModel = File.ReadAllText(RunMatUiAutomationFacade.GetRepoFilePath(@"src\Meridian.Wpf\ViewModels\AggregatePortfolioViewModel.cs"));

        xaml.Should().NotContain("<DataGrid");
        xaml.Should().Contain("AggregatePortfolioActionStrip");
        xaml.Should().Contain("AggregatePortfolioWorkbench");
        xaml.Should().Contain("WorkstationTableInspectorControl");
        xaml.Should().Contain("TableHeaderContent");
        xaml.Should().Contain("EmptyContent");
        xaml.Should().Contain("AggregatePortfolioPositionsGrid");
        xaml.Should().Contain("AggregatePortfolioSelectionInspector");
        xaml.Should().Contain("AggregatePortfolioActionInspector");
        xaml.Should().Contain("AggregatePortfolioConcentrationStrip");
        xaml.Should().NotContain("{DynamicResource PrimaryTextBrush}");
        xaml.Should().Contain("Gross cost exposure").And.Contain("Net cost exposure");
        xaml.Should().Contain("Exposure.CalculatedAtText").And.Contain("Exposure.CoverageText");
        xaml.Should().Contain("AutomationProperties.LiveSetting=\"Polite\"");
        xaml.Should().NotContain("StringFormat=C");
        viewModel.Should().NotContain("{0:C");
        xaml.Should().Contain("AggregatePositionsEmptyStatePanel");
        xaml.Should().Contain("AggregatePositionsEmptyStateTitle");
        xaml.Should().Contain("AggregatePositionsEmptyStateDetail");
        xaml.Should().Contain("AggregatePositionsEmptyStateRefreshButton");
        xaml.Should().Contain("Table=\"{Binding PositionsTable}\"");
        xaml.Should().Contain("SelectedItem=\"{Binding SelectedPosition, Mode=TwoWay}\"");
        xaml.Should().Contain("Inspector=\"{Binding SelectedPositionInspector}\"");
        xaml.Should().Contain("{Binding IsPositionsEmptyStateVisible");
        xaml.Should().Contain("{Binding PositionsEmptyStateTitle}");
        xaml.Should().Contain("{Binding PositionsEmptyStateDetail}");
        // The shell Refresh reloads this page through RefreshCommand; only the empty-state action stays local.
        xaml.Should().Contain("ActionCommand=\"{Binding RefreshCommand}\"");
        xaml.Should().NotContain("AggregatePortfolioRefreshButton");
        xaml.Should().NotContain("AggregatePortfolioInspectorRefreshButton");
        xaml.Should().NotContain("Content=\"Refresh\"");
        xaml.Should().NotContain("Content=\"Refresh Portfolio\"");
        viewModel.Should().Contain("public IAsyncRelayCommand RefreshCommand { get; }");
        xaml.Should().Contain("ToolTip=\"{Binding SelectedSecurityTooltip}\"");
        xaml.Should().Contain("ToolTipService.ShowOnDisabled=\"True\"");
        viewModel.Should().Contain("public WorkstationTableModel<AggregatedPositionRow> PositionsTable { get; }");
        viewModel.Should().Contain("public InspectorPanelModel SelectedPositionInspector");
        viewModel.Should().Contain("public bool CanOpenSelectedSecurity");
    }

    private static HttpResponseMessage Snapshot(string[] symbols)
    {
        object Cost(string basis) => new
        {
            basis,
            currency = "CAD",
            exactValue = (symbols.Length * 10).ToString(System.Globalization.CultureInfo.InvariantCulture),
            availability = "Complete",
            coveredCount = symbols.Length,
            totalCount = symbols.Length
        };

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                positions = symbols.Select(symbol => new
                {
                    symbol,
                    totalQuantity = 1,
                    longQuantity = 1,
                    shortQuantity = 0,
                    weightedAverageCost = 10,
                    totalUnrealisedPnl = 1,
                    contributions = new[] { new { runId = "a" } }
                }),
                grossCostExposure = Cost("GrossCostExposure"),
                netCostExposure = Cost("NetCostExposure"),
                asOf = DateTimeOffset.UnixEpoch,
                top5Concentrations = symbols
            }))
        };
    }

    private sealed class Factory(Func<CancellationToken, Task<HttpResponseMessage>> send) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(send));
    }

    private sealed class Handler(Func<CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(cancellationToken);
    }
}
