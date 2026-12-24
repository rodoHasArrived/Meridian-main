using System.Windows;
using System.Windows.Controls;
using Meridian.Wpf.Controls;
using Meridian.Wpf.Tests.Support;

namespace Meridian.Wpf.Tests.Views;

public sealed class WorkspacePageScrollTests
{
    [Fact]
    public void Page_WhenWindowIsTallEnough_ShouldFillItWithoutScrolling()
    {
        WpfTestThread.Run(() =>
        {
            var (viewer, body) = LayOutPage(windowHeight: 600);

            viewer.ScrollableHeight.Should().Be(0);
            body.ActualHeight.Should().Be(500, "the star row takes the height the header leaves");
        });
    }

    [Fact]
    public void Page_WhenWindowIsTooShort_ShouldKeepRowMinimumsAndScroll()
    {
        WpfTestThread.Run(() =>
        {
            var (viewer, body) = LayOutPage(windowHeight: 250);

            body.ActualHeight.Should().Be(200, "the row keeps its minimum height");
            viewer.ScrollableHeight.Should().Be(50);
        });
    }

    // A 100-high header above a star row whose own content is much taller than any window here.
    private static (WorkspacePageScrollViewer Viewer, ScrollViewer Body) LayOutPage(double windowHeight)
    {
        var body = new ScrollViewer { Content = new Border { Height = 2000 } };
        Grid.SetRow(body, 1);
        var page = new WorkspacePageGrid
        {
            RowDefinitions =
            {
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 200 }
            },
            Children = { new Border { Height = 100 }, body }
        };
        var viewer = new WorkspacePageScrollViewer { Content = page };
        var size = new Size(400, windowHeight);
        viewer.Measure(size);
        viewer.Arrange(new Rect(size));
        viewer.UpdateLayout();
        return (viewer, body);
    }
}
