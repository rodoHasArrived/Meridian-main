using System.Collections.Specialized;
using System.Windows.Threading;
using Meridian.Ui.Services;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;
using static Meridian.Wpf.Tests.Support.FakePositionBook;

namespace Meridian.Wpf.Tests.ViewModels;

/// <summary>
/// Guards the periodic refresh: rows are updated in place, and refreshes never overlap.
/// </summary>
public sealed partial class PositionBlotterViewModelTests
{
    [Fact]
    public void Refresh_UnchangedSnapshot_RaisesNoRowOrListNotification()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m), Position("TSLA", -25m, -3m));
            using var api = new ApiClientService(book);
            using var vm = new PositionBlotterViewModel(api, NavigationService.Instance);
            await vm.RefreshCommand.ExecuteAsync(null);
            vm.Groups[0].Entries[0].IsSelected = true;

            var changes = RecordRowChanges(vm);
            // A new broker read: every action key changes, no displayed value does.
            book.Observation = "read-2";
            await vm.RefreshCommand.ExecuteAsync(null);

            changes.Should().BeEmpty();
            vm.Groups[0].Entries[0].PositionKey.Should().Contain("read-2", "the next action must name the newest read");
        });
    }

    [Fact]
    public void Refresh_OneRowChanges_NotifiesOnlyThatRowAndItsGroup()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m), Position("TSLA", -25m, -3m));
            using var api = new ApiClientService(book);
            using var vm = new PositionBlotterViewModel(api, NavigationService.Instance);
            await vm.RefreshCommand.ExecuteAsync(null);

            var changes = RecordRowChanges(vm);
            book.Positions = [Position("AAPL", 100m, -7m), Position("TSLA", -25m, -3m)];
            await vm.RefreshCommand.ExecuteAsync(null);

            changes.Should().BeEquivalentTo(
            [
                "AAPL row UnrealisedPnl", "AAPL row UnrealisedPnlText", "AAPL row PnlBrush",
                "AAPL group TotalPnl", "AAPL group TotalPnlText", "AAPL group TotalPnlBrush"
            ]);
        });
    }

    [Fact]
    public void Refresh_KeepsSelectionAndCollapsedGroupsAndRowObjects()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m), Position("MSFT", 10m, 1m), Position("TSLA", -25m, -3m));
            using var api = new ApiClientService(book);
            using var vm = new PositionBlotterViewModel(api, NavigationService.Instance);
            await vm.RefreshCommand.ExecuteAsync(null);
            var apple = vm.Groups[0].Entries[0];
            apple.IsSelected = true;
            vm.ToggleGroupCommand.Execute(vm.Groups[2]);

            book.Positions = [Position("TSLA", -30m, -4m), Position("NVDA", 7m, 2m), Position("AAPL", 120m, 6m)];
            await vm.RefreshCommand.ExecuteAsync(null);

            vm.Groups.Select(group => group.Name).Should().Equal("AAPL", "NVDA", "TSLA");
            vm.Groups[0].Entries[0].Should().BeSameAs(apple);
            apple.IsSelected.Should().BeTrue();
            vm.SelectedGrossQuantityText.Should().Be("120");
            vm.TerminateCommand.CanExecute(null).Should().BeTrue();
            vm.Groups[2].IsExpanded.Should().BeFalse();
            vm.DisplayRows.Should().Equal(
                vm.Groups[0], apple, vm.Groups[1], vm.Groups[1].Entries[0], vm.Groups[2]);
        });
    }

    [Fact]
    public void Refresh_PositionFlipsDirection_DoesNotInheritTheSelection()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m));
            using var api = new ApiClientService(book);
            using var vm = new PositionBlotterViewModel(api, NavigationService.Instance);
            await vm.RefreshCommand.ExecuteAsync(null);
            vm.Groups[0].Entries[0].IsSelected = true;

            book.Positions = [Position("AAPL", -100m, 5m)];
            await vm.RefreshCommand.ExecuteAsync(null);

            vm.SelectedPositionCount.Should().Be(0);
            vm.Groups[0].IsSelected.Should().BeFalse();
            vm.TerminateCommand.CanExecute(null).Should().BeFalse();
        });
    }

    [Fact]
    public void Refresh_RandomSnapshots_MatchAFreshlyLoadedBlotter()
    {
        WpfTestThread.Run(async () =>
        {
            var random = new Random(7);
            var book = new FakePositionBook();
            using var api = new ApiClientService(book);
            using var updated = new PositionBlotterViewModel(api, NavigationService.Instance);

            for (var step = 0; step < 40; step++)
            {
                book.Observation = $"read-{step}";
                book.Positions = Enumerable.Range(0, 24)
                    .Where(_ => random.Next(4) > 0)
                    .Select(id => Position($"S{id}", random.Next(1, 50) * (id % 2 == 0 ? 1 : -1), random.Next(-20, 20)) with
                    {
                        UnderlyingSymbol = $"U{random.Next(5)}",
                        Expiration = new DateOnly(2027, 1, 1 + id % 3)
                    })
                    .ToArray();
                random.Shuffle(book.Positions);

                await updated.RefreshCommand.ExecuteAsync(null);
                using var rebuilt = new PositionBlotterViewModel(api, NavigationService.Instance);
                await rebuilt.RefreshCommand.ExecuteAsync(null);

                Describe(updated).Should().Equal(Describe(rebuilt));
                updated.RowCount.Should().Be(rebuilt.RowCount);
                updated.GroupCount.Should().Be(rebuilt.GroupCount);
                updated.StatusText.Should().Be(rebuilt.StatusText);
            }
        });
    }

    [Fact]
    public void AutoRefresh_WhileARefreshIsInFlight_IsSkippedAndDoesNotCancelIt()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m)) { Gate = NewGate() };
            using var api = new ApiClientService(book);
            using var vm = new PositionBlotterViewModel(api, NavigationService.Instance);

            var pending = vm.ActivateAsync();
            (await vm.TryAutoRefreshAsync()).Should().BeFalse();
            book.ReadCount.Should().Be(1);

            book.Gate.SetResult();
            await pending;
            vm.RowCount.Should().Be(1);

            (await vm.TryAutoRefreshAsync()).Should().BeTrue("the finished refresh must release the gate");
            book.ReadCount.Should().Be(2);
        });
    }

    [Fact]
    public void RequestedRefresh_WhileATickIsInFlight_ReadsAgainAfterIt()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m));
            using var api = new ApiClientService(book);
            using var vm = new PositionBlotterViewModel(api, NavigationService.Instance);
            await vm.ActivateAsync();
            book.Gate = NewGate();

            var tick = vm.TryAutoRefreshAsync();
            var requested = vm.RefreshCommand.ExecuteAsync(null);
            book.ReadCount.Should().Be(2, "the two reads must not overlap");

            book.Gate.SetResult();
            await tick;
            await requested;
            book.ReadCount.Should().Be(3);
        });
    }

    [Fact]
    public void AutoRefresh_StopsWhileThePageIsHiddenAndWhenItCloses()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m));
            using var api = new ApiClientService(book);
            var vm = new PositionBlotterViewModel(api, NavigationService.Instance);
            await vm.ActivateAsync();
            vm.IsAutoRefreshRunning.Should().BeTrue();

            vm.SetPageVisible(false);
            vm.IsAutoRefreshRunning.Should().BeFalse();
            (await vm.TryAutoRefreshAsync()).Should().BeFalse();
            book.ReadCount.Should().Be(1);

            vm.SetPageVisible(true);
            vm.IsAutoRefreshRunning.Should().BeTrue();
            book.ReadCount.Should().Be(2, "showing the page refreshes at once");

            vm.Dispose();
            vm.IsAutoRefreshRunning.Should().BeFalse();
            (await vm.TryAutoRefreshAsync()).Should().BeFalse();
        });
    }

    [Fact]
    public void ActivateAsync_PageClosesDuringTheFirstRead_LeavesTheTimerStopped()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m)) { Gate = NewGate() };
            using var api = new ApiClientService(book);
            var vm = new PositionBlotterViewModel(api, NavigationService.Instance);

            var activation = vm.ActivateAsync();
            vm.Dispose();
            book.Gate.SetResult();

            await FluentActions.Awaiting(() => activation).Should().ThrowAsync<OperationCanceledException>();
            vm.IsAutoRefreshRunning.Should().BeFalse();
        });
    }

    [Fact]
    public void Terminate_ClearsTheSelectionSoASecondClickCannotRepeatIt()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m));
            using var api = new ApiClientService(book);
            using var vm = new PositionBlotterViewModel(api, NavigationService.Instance);
            await vm.RefreshCommand.ExecuteAsync(null);
            vm.Groups[0].Entries[0].IsSelected = true;

            await vm.TerminateCommand.ExecuteAsync(null);

            book.ActionKeys.Should().Equal($"{Account}/AAPL-read-1");
            vm.SelectedPositionCount.Should().Be(0);
            vm.TerminateCommand.CanExecute(null).Should().BeFalse();
            vm.StatusText.Should().Be("Close submitted for 1 position(s).");
        });
    }

    [Fact]
    public void Terminate_RefreshDuringTheBatch_StillSendsTheKeysTheOperatorConfirmed()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(Position("AAPL", 100m, 5m), Position("TSLA", 10m, 1m));
            using var api = new ApiClientService(book);
            using var vm = new PositionBlotterViewModel(api, NavigationService.Instance);
            await vm.ActivateAsync();
            vm.IsAllSelected = true;
            var dispatcher = Dispatcher.CurrentDispatcher;
            book.BeforeAction = async () =>
            {
                book.BeforeAction = null;
                book.Observation = "read-2";
                // The request may run off the UI thread; the timer always ticks on it.
                await dispatcher.InvokeAsync(() => vm.TryAutoRefreshAsync()).Task.Unwrap();
            };

            await vm.TerminateCommand.ExecuteAsync(null);

            book.ActionKeys.Should().Equal($"{Account}/AAPL-read-1", $"{Account}/TSLA-read-1");
        });
    }

    [Fact]
    public void CollapsingAGroup_RemovesOnlyItsRowsFromTheDisplayedList()
    {
        WpfTestThread.Run(() =>
        {
            using var vm = CreateLoadedViewModel(
                CreateEntry("AAPL", "AAPL equity long", "T-1", 100m, 12.34m),
                CreateEntry("TSLA", "TSLA short hedge", "T-2", -25m, -5.50m));
            var changes = RecordRowChanges(vm);

            vm.ToggleGroupCommand.Execute(vm.Groups[0]);

            vm.DisplayRows.Should().Equal(vm.Groups[0], vm.Groups[1], vm.Groups[1].Entries[0]);
            changes.Should().BeEquivalentTo(["AAPL group IsExpanded", "AAPL group ExpandIcon", "DisplayRows Remove"]);

            vm.ToggleGroupCommand.Execute(vm.Groups[0]);
            vm.DisplayRows.Should().HaveCount(4);
        });
    }

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static IEnumerable<string> Describe(PositionBlotterViewModel vm) =>
        vm.DisplayRows.Select(row => row switch
        {
            BlotterGroup group =>
                $"{group.Name} {group.Count} {group.NetQuantity} {group.TotalPnlText} {group.IsSelected}",
            BlotterEntry entry =>
                $"{entry.Group} {entry.ProductDescription} {entry.QuantityText} {entry.UnrealisedPnlText} {entry.Expiry} {entry.PositionKey}",
            _ => "?"
        });

    private static List<string> RecordRowChanges(PositionBlotterViewModel vm)
    {
        var changes = new List<string>();
        Listen(vm.Groups, nameof(vm.Groups));
        Listen(vm.DisplayRows, nameof(vm.DisplayRows));
        Listen(vm.SelectedPositionPreviews, nameof(vm.SelectedPositionPreviews));
        foreach (var group in vm.Groups)
        {
            Listen(group.Entries, $"{group.Name} entries");
            group.PropertyChanged += (_, e) => changes.Add($"{group.Name} group {e.PropertyName}");
            foreach (var entry in group.Entries)
            {
                entry.PropertyChanged += (_, e) => changes.Add($"{entry.Group} row {e.PropertyName}");
            }
        }

        return changes;

        void Listen(INotifyCollectionChanged list, string name) =>
            list.CollectionChanged += (_, e) => changes.Add($"{name} {e.Action}");
    }
}
