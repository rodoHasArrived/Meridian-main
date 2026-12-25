using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Meridian.Ui.Services;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;
using Meridian.Wpf.Views;

namespace Meridian.Wpf.Tests.Views;

public sealed class PositionBlotterPageVirtualizationTests
{
    private const int GroupCount = 10;
    private const int RowsPerGroup = 100;

    [Fact]
    public void Rows_ForALargeBook_CreateVisualsOnlyForWhatIsOnScreen()
    {
        WpfTestThread.Run(() =>
        {
            using var viewModel = CreateLargeBook();
            var (page, rows) = LayOutPage(viewModel);

            rows.Items.Count.Should().Be(GroupCount * (RowsPerGroup + 1));
            Containers(rows).Should().NotBeEmpty()
                .And.HaveCountLessThan(200, "a 900 pixel page shows a few dozen rows of the 1,010");

            // The end of the list is reachable, and scrolling there does not keep every row alive.
            var viewer = Descendants<ScrollViewer>(rows).First();
            viewer.ScrollToEnd();
            page.UpdateLayout();
            Containers(rows).Select(container => container.Content)
                .Should().Contain(viewModel.Groups[^1].Entries[^1]);
            Containers(rows).Should().HaveCountLessThan(200);
        });
    }

    [Fact]
    public void Rows_AreNotInsideAnElementThatGivesThemUnlimitedHeight()
    {
        WpfTestThread.Run(() =>
        {
            using var viewModel = CreateLargeBook();
            var (_, rows) = LayOutPage(viewModel);

            for (var parent = VisualTreeHelper.GetParent(rows); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            {
                parent.Should().NotBeAssignableTo<ScrollViewer>().And.NotBeAssignableTo<StackPanel>();
            }
        });
    }

    private static PositionBlotterViewModel CreateLargeBook()
    {
        var viewModel = new PositionBlotterViewModel(ApiClientService.Instance, NavigationService.Instance);
        viewModel.LoadEntriesForTests(
            from groupIndex in Enumerable.Range(0, GroupCount)
            from rowIndex in Enumerable.Range(0, RowsPerGroup)
            select new BlotterEntry
            {
                Group = $"GROUP{groupIndex}",
                ProductDescription = $"Product {groupIndex}-{rowIndex}",
                TradeId = $"T-{groupIndex}-{rowIndex}",
                Quantity = 1m
            });
        return viewModel;
    }

    // Laid out without a window, so the page does not load and start its own service read.
    private static (PositionBlotterPage Page, ItemsControl Rows) LayOutPage(PositionBlotterViewModel viewModel)
    {
        var page = new PositionBlotterPage(operatingContextService: null) { DataContext = viewModel };
        RunMatUiAutomationFacade.DrainDispatcher();
        var size = new Size(1280, 900);
        page.Measure(size);
        page.Arrange(new Rect(size));
        page.UpdateLayout();
        return (page, (ItemsControl)page.FindName("PositionBlotterRows"));
    }

    private static List<ContentPresenter> Containers(ItemsControl rows) =>
        Descendants<VirtualizingStackPanel>(rows).Single().Children.OfType<ContentPresenter>().ToList();

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var descendant in Descendants<T>(child))
            {
                yield return descendant;
            }
        }
    }
}
