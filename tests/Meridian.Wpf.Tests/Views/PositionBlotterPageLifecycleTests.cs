using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Meridian.Ui.Services;
using Meridian.Wpf.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;
using Meridian.Wpf.Views;

namespace Meridian.Wpf.Tests.Views;

public sealed class PositionBlotterPageLifecycleTests
{
    /// <summary>
    /// The Trading layout docks the blotter as one of several tabs. Selecting another tab unloads the
    /// page, and selecting the blotter again loads the same page.
    /// </summary>
    [Fact]
    public void TabSwitch_AwayAndBack_PausesThenRefreshesTheSamePage()
    {
        WpfTestThread.Run(async () =>
        {
            var book = new FakePositionBook(FakePositionBook.Position("AAPL", 100m, 5m));
            using var api = new ApiClientService(book);
            using var viewModel = new PositionBlotterViewModel(api, NavigationService.Instance);
            var page = new PositionBlotterPage(viewModel);
            var frame = new Frame { NavigationUIVisibility = System.Windows.Navigation.NavigationUIVisibility.Hidden };
            frame.Navigate(page);
            var tabs = new TabControl
            {
                Items =
                {
                    new TabItem { Header = "Blotter", Content = frame },
                    new TabItem { Header = "Order book", Content = new TextBlock() }
                }
            };
            var window = new Window { Width = 1280, Height = 900, ShowInTaskbar = false, Content = tabs };
            try
            {
                window.Show();
                await WaitUntilAsync(() => viewModel.RowCount == 1);
                viewModel.IsAutoRefreshRunning.Should().BeTrue();

                tabs.SelectedIndex = 1;
                await WaitUntilAsync(() => !page.IsLoaded);
                viewModel.IsAutoRefreshRunning.Should().BeFalse();

                var readsBeforeReturn = book.ReadCount;
                tabs.SelectedIndex = 0;
                await WaitUntilAsync(() => page.IsLoaded && book.ReadCount > readsBeforeReturn);
                viewModel.IsAutoRefreshRunning.Should().BeTrue();
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20), "the page should have reached the expected state");
            await Task.Delay(20);
        }
    }
}
