using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Meridian.Wpf.Controls;

/// <summary>
/// Scrolls a workspace page only when the window is too small for it. When the page fits, its
/// <see cref="WorkspacePageGrid"/> fills the window exactly as it would without scrolling.
/// </summary>
public sealed class WorkspacePageScrollViewer : ScrollViewer
{
    public WorkspacePageScrollViewer()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Focusable = false;
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Content is WorkspacePageGrid page)
        {
            page.SetAvailableHeight(constraint.Height - page.Margin.Top - page.Margin.Bottom);
        }

        return base.MeasureOverride(constraint);
    }

    // An inner scroll viewer swallows the wheel even when it has nothing left to scroll, which
    // would leave the page stuck under the pointer.
    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        base.OnPreviewMouseWheel(e);
        if (!e.Handled && CanScroll(this, e.Delta) && !InnerScrollViewerTakes(e.OriginalSource as DependencyObject, e.Delta))
        {
            ScrollToVerticalOffset(VerticalOffset - e.Delta);
            e.Handled = true;
        }
    }

    private bool InnerScrollViewerTakes(DependencyObject? source, int delta)
    {
        for (var current = source; !ReferenceEquals(current, this); current = ParentOf(current))
        {
            // The pointer is over a popup, which is outside the page's visual tree.
            if (current is null)
            {
                return true;
            }

            if (current is ScrollViewer inner && CanScroll(inner, delta))
            {
                return true;
            }
        }

        return false;
    }

    private static bool CanScroll(ScrollViewer viewer, int delta)
        => delta > 0 ? viewer.VerticalOffset > 0 : viewer.VerticalOffset < viewer.ScrollableHeight;

    private static DependencyObject? ParentOf(DependencyObject element)
        => element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
}

/// <summary>
/// The page grid inside a <see cref="WorkspacePageScrollViewer"/>. A scroll viewer offers its content
/// unlimited height, which would stop star rows from sharing the window; this measures against the
/// visible height instead, so the page grows past it only when its rows' minimums need more.
/// </summary>
public sealed class WorkspacePageGrid : Grid
{
    private double _availableHeight = double.PositiveInfinity;

    internal void SetAvailableHeight(double height)
    {
        height = Math.Max(0, height);
        if (height != _availableHeight)
        {
            _availableHeight = height;
            InvalidateMeasure();
        }
    }

    protected override Size MeasureOverride(Size constraint)
        => base.MeasureOverride(new Size(constraint.Width, Math.Min(constraint.Height, _availableHeight)));
}
