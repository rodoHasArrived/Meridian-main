using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Meridian.Wpf.Tests.Support;
using NavigationService = Meridian.Wpf.Services.NavigationService;

namespace Meridian.Wpf.Tests.Views;

/// <summary>
/// Renders the shell, a Trading page, an Accounting page and Settings at 100, 150 and 200 percent
/// display scaling and fails when a label is cut off. IBM Plex has different metrics from the
/// Segoe faces these layouts were first sized for, so a fixed height or width that used to fit can
/// clip. Each render is kept as a PNG for review. The desktop ships one light palette, so there is
/// no dark render to take.
/// </summary>
[Collection("NavigationServiceSerialCollection")]
public sealed class DesktopRenderingScaleTests
{
    // Logical window sizes: the default window at 100%, a 1920x1080 display at 150%, and the
    // smallest window the shell allows at 200%.
    [Theory]
    [InlineData("Shell", 1.0, 1400, 900)]
    [InlineData("Shell", 1.5, 1280, 720)]
    [InlineData("Shell", 2.0, 900, 600)]
    [InlineData("TradingShell", 1.0, 1400, 900)]
    [InlineData("TradingShell", 1.5, 1280, 720)]
    [InlineData("TradingShell", 2.0, 900, 600)]
    [InlineData("AccountingShell", 1.0, 1400, 900)]
    [InlineData("AccountingShell", 1.5, 1280, 720)]
    [InlineData("AccountingShell", 2.0, 900, 600)]
    [InlineData("Settings", 1.0, 1400, 900)]
    [InlineData("Settings", 1.5, 1280, 720)]
    [InlineData("Settings", 2.0, 900, 600)]
    public void Page_AtDisplayScale_ShouldNotClipLabels(string pageTag, double scale, double width, double height)
    {
        WpfTestThread.Run(() =>
        {
            using var facade = new MainPageUiAutomationFacade();
            if (pageTag != "Shell")
            {
                facade.OpenCommandPalettePage(pageTag);
            }

            var page = facade.Page;
            var size = new Size(width, height);
            var hostedPages = LoadHostedPages(page, size, scale);
            var expectedPage = NavigationService.Instance.GetPageType(facade.ViewModel.CurrentPageTag);
            hostedPages.Select(hosted => hosted.GetType()).Should().Contain(expectedPage!, "the render must show the page");

            LayOut(page, size, scale);
            // Layout can create elements, such as list rows, that start at the process scale.
            LayOut(page, size, scale);

            Save(page, pageTag, scale, width, height);

            var labels = VisibleDescendants(page).OfType<TextBlock>().Where(IsPlainLabel).ToArray();
            labels.Should().NotBeEmpty();
            labels.Should().OnlyContain(
                label => VisualTreeHelper.GetDpi(label).DpiScaleX == scale,
                "every label must be laid out at the scale under test");
            var cutOff = labels.Select(label => DescribeIfCutOff(label, page)).OfType<string>().Distinct().ToArray();

            foreach (var hosted in hostedPages)
            {
                hosted.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent, hosted));
            }

            cutOff.Should().BeEmpty();
        });
    }

    // WPF raises Loaded only inside a shown window. Pages fill themselves in on Loaded, and a host
    // page adds the page inside it then, so raise it on each hosted page as it appears.
    private static List<Page> LoadHostedPages(Page shell, Size size, double scale)
    {
        var loaded = new List<Page>();
        while (true)
        {
            LayOut(shell, size, scale);
            var next = VisibleDescendants(shell).OfType<Page>()
                .FirstOrDefault(page => page != shell && !loaded.Contains(page));
            if (next is null)
            {
                return loaded;
            }

            loaded.Add(next);
            next.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, next));
            RunMatUiAutomationFacade.DrainDispatcher();
        }
    }

    // Outside a per-monitor-aware process an element does not take the scale of the parent it is
    // added to, so the scale is set on the loaded tree and every element is measured again.
    private static void LayOut(Page page, Size size, double scale)
    {
        VisualTreeHelper.SetRootDpi(page, new DpiScale(scale, scale));
        foreach (var element in VisibleDescendants(page).OfType<UIElement>())
        {
            element.InvalidateMeasure();
        }

        page.Width = size.Width;
        page.Height = size.Height;
        page.Measure(size);
        page.Arrange(new Rect(size));
        page.UpdateLayout();
    }

    // Trimmed labels show an ellipsis by design, and text inside a scroll viewport can be scrolled to.
    private static bool IsPlainLabel(TextBlock label)
        => label.Opacity > 0
            && label.ActualWidth > 0
            && !string.IsNullOrWhiteSpace(label.Text)
            && label.TextTrimming == TextTrimming.None;

    // WPF records a layout clip on an element whose content needs more room than it was given. The
    // clip on a container also cuts off the labels inside it, so check every container up to the
    // nearest scroll viewport. Half a device-independent pixel allows for snapping.
    private static string? DescribeIfCutOff(TextBlock label, Page page)
    {
        var text = new Rect(0, 0, label.ActualWidth, label.ActualHeight);
        for (DependencyObject? current = label; current is not null and not ScrollContentPresenter; current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement element && LayoutInformation.GetLayoutClip(element) is { } clip)
            {
                var bounds = label.TransformToAncestor(element).TransformBounds(text);
                var shown = Rect.Intersect(bounds, clip.Bounds);
                if (shown.IsEmpty || bounds.Width - shown.Width > 0.5 || bounds.Height - shown.Height > 0.5)
                {
                    return $"'{label.Text}' in {NameOf(label)}: needs {bounds.Width:F1}x{bounds.Height:F1}, "
                        + $"shows {(shown.IsEmpty ? "nothing" : $"{shown.Width:F1}x{shown.Height:F1}")}, cut by {element.GetType().Name} {NameOf(element)}";
                }
            }

            if (ReferenceEquals(current, page))
            {
                break;
            }
        }

        return null;
    }

    private static string NameOf(FrameworkElement element)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement { Name.Length: > 0 } named)
            {
                return named.Name;
            }
        }

        return "(unnamed)";
    }

    // The page is never shown in a window, so visibility is read from each element, not IsVisible.
    private static IEnumerable<DependencyObject> VisibleDescendants(DependencyObject root)
    {
        if (root is UIElement { Visibility: not Visibility.Visible })
        {
            yield break;
        }

        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            foreach (var descendant in VisibleDescendants(VisualTreeHelper.GetChild(root, index)))
            {
                yield return descendant;
            }
        }
    }

    // The Targeted Test workflow uploads this directory with the test results.
    private static void Save(Visual root, string pageTag, double scale, double width, double height)
    {
        var bitmap = new RenderTargetBitmap((int)(width * scale), (int)(height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var directory = Path.Combine(
            Path.GetDirectoryName(RunMatUiAutomationFacade.GetRepoFilePath("Meridian.sln"))!,
            "artifacts", "test-results", "targeted-dotnet", "desktop-rendering");
        Directory.CreateDirectory(directory);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(directory, $"{pageTag}-{scale * 100:F0}.png"));
        encoder.Save(file);
    }
}
