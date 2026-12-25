using System.Net;
using Meridian.Ui.Services;
using Meridian.Wpf.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;
using static Meridian.Wpf.Tests.Support.FakePositionBook;

namespace Meridian.Wpf.Tests.ViewModels;

/// <summary>
/// Guards what a refresh must not carry over or lose: hidden selections, a page that was left and
/// shown again, and a read that failed.
/// </summary>
public sealed partial class PositionBlotterViewModelTests
{
    [Fact]
    public void Filter_HidesASelectedRow_ALaterActionDoesNotIncludeIt()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m), Position("MSFT", 10m, 1m));
            using var api = new ApiClientService(book);
            using var vm = new PositionBlotterViewModel(api, NavigationService.Instance);
            await vm.ActivateAsync();
            vm.Groups[0].Entries[0].IsSelected = true;

            vm.FilterSearchText = "MSFT";
            await vm.TryAutoRefreshAsync();
            vm.FilterSearchText = string.Empty;

            vm.RowCount.Should().Be(2);
            vm.SelectedPositionCount.Should().Be(0);
            vm.Groups[0].IsSelected.Should().BeFalse();
            vm.TerminateCommand.CanExecute(null).Should().BeFalse();

            vm.Groups[1].Entries[0].IsSelected = true;
            await vm.TerminateCommand.ExecuteAsync(null);
            book.ActionKeys.Should().Equal($"{Account}/MSFT-read-1");
        });
    }

    [Fact]
    public void ActivateAgain_AfterThePageWasLeft_ReadsAtOnceAndKeepsTheSelection()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m), Position("MSFT", 10m, 1m));
            using var api = new ApiClientService(book);
            using var vm = new PositionBlotterViewModel(api, NavigationService.Instance);
            await vm.ActivateAsync();
            var apple = vm.Groups[0].Entries[0];
            apple.IsSelected = true;

            vm.Deactivate();
            vm.IsAutoRefreshRunning.Should().BeFalse();
            (await vm.TryAutoRefreshAsync()).Should().BeFalse();
            book.ReadCount.Should().Be(1);

            book.Positions[0] = Position("AAPL", 80m, 4m);
            await vm.ActivateAsync();
            vm.IsAutoRefreshRunning.Should().BeTrue();
            book.ReadCount.Should().Be(2);
            vm.Groups[0].Entries[0].Should().BeSameAs(apple);
            apple.Quantity.Should().Be(80m);

            await vm.TerminateCommand.ExecuteAsync(null);
            book.ActionKeys.Should().Equal($"{Account}/AAPL-read-1");
        });
    }

    [Fact]
    public void ActivateAgain_WhileTheCancelledReadIsStillEnding_ReadsAgain()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m)) { Gate = NewGate() };
            using var api = new ApiClientService(book);
            using var vm = new PositionBlotterViewModel(api, NavigationService.Instance);

            var left = vm.ActivateAsync();
            vm.Deactivate();
            book.Gate = null;
            var returned = vm.ActivateAsync();

            await FluentActions.Awaiting(() => left).Should().ThrowAsync<OperationCanceledException>();
            await returned;
            vm.RowCount.Should().Be(1);
            vm.IsAutoRefreshRunning.Should().BeTrue();
        });
    }

    [Fact]
    public void Terminate_PageLeftDuringTheBatch_StillSendsEveryClose()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m), Position("TSLA", 10m, 1m));
            using var api = new ApiClientService(book);
            using var vm = new PositionBlotterViewModel(api, NavigationService.Instance);
            await vm.ActivateAsync();
            vm.IsAllSelected = true;
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            book.BeforeAction = async () => await dispatcher.InvokeAsync(vm.Deactivate);

            await vm.TerminateCommand.ExecuteAsync(null);

            book.ActionKeys.Should().Equal($"{Account}/AAPL-read-1", $"{Account}/TSLA-read-1");
            vm.SelectedPositionCount.Should().Be(0);
            vm.IsAutoRefreshRunning.Should().BeFalse();
        });
    }

    [Fact]
    public void FailedRead_KeepsTheRowsAndSelection_AndDisablesActionsUntilTheNextGoodRead()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m), Position("TSLA", -25m, -3m));
            using var api = new ApiClientService(book);
            using var vm = new PositionBlotterViewModel(api, NavigationService.Instance);
            await vm.ActivateAsync();
            vm.Groups[0].Entries[0].IsSelected = true;
            var changes = RecordRowChanges(vm);

            book.Failure = HttpStatusCode.ServiceUnavailable;
            await vm.TryAutoRefreshAsync();

            changes.Should().BeEmpty("the list, its scroll position and the selection stay");
            vm.HasStaleRows.Should().BeTrue();
            vm.StaleRowsText.Should().Contain($"last read at {vm.TradeTimeText}");
            vm.StatusText.Should().Contain("last read at");
            vm.SelectedPositionCount.Should().Be(1);
            vm.TerminateCommand.CanExecute(null).Should().BeFalse();
            vm.UpsizeCommand.CanExecute(null).Should().BeFalse();
            vm.SelectionActionStateText.Should().Contain("disabled until the positions can be read again");

            book.Failure = null;
            await vm.TryAutoRefreshAsync();

            changes.Should().BeEmpty();
            vm.HasStaleRows.Should().BeFalse();
            vm.StatusText.Should().Be("2 rows across 2 groups displayed from Test broker.");
            vm.TerminateCommand.CanExecute(null).Should().BeTrue();
        });
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public void RefusedRead_ClearsTheRows(HttpStatusCode status)
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m));
            using var api = new ApiClientService(book);
            using var vm = new PositionBlotterViewModel(api, NavigationService.Instance);
            await vm.ActivateAsync();

            book.Failure = status;
            await vm.TryAutoRefreshAsync();

            vm.HasRows.Should().BeFalse();
            vm.HasStaleRows.Should().BeFalse();
        });
    }

    [Fact]
    public void SelectAll_RecalculatesTheSelectionSummaryOnce()
    {
        WpfTestThread.Run(() =>
        {
            using var vm = CreateLoadedViewModel(
                CreateEntry("AAPL", "AAPL equity long", "T-1", 100m, 1m),
                CreateEntry("AAPL", "AAPL second lot", "T-2", 50m, 1m),
                CreateEntry("TSLA", "TSLA short hedge", "T-3", -25m, 1m));
            var counts = new List<int>();
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(vm.SelectedPositionCount))
                {
                    counts.Add(vm.SelectedPositionCount);
                }
            };

            vm.IsAllSelected = true;
            vm.Groups.Should().OnlyContain(group => group.IsSelected);
            vm.IsAllSelected = false;

            counts.Should().Equal(3, 0);
            vm.Groups.Should().OnlyContain(group => !group.IsSelected);
        });
    }
}
