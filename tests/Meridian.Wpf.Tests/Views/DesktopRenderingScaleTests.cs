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
                var pageType = NavigationService.Instance.GetPageType(pageTag);
                pageType.Should().NotBeNull();
                VisibleDescendants(facade.Page).Should().Contain(
                    element => pageType!.IsInstanceOfType(element),
                    "the render must show {0}",
                    pageTag);
            }

            var page = facade.Page;
            var size = new Size(width, height);
            page.Width = width;
            page.Height = height;
            LayOut(page, size, scale);
            // Layout can create elements, such as list rows, that start at the process scale.
            LayOut(page, size, scale);

            Save(page, pageTag, scale, width, height);

            var labels = VisibleDescendants(page).OfType<TextBlock>().Where(IsPlainLabel).ToArray();
            labels.Should().NotBeEmpty();
            labels.Should().OnlyContain(
                label => VisualTreeHelper.GetDpi(label).DpiScaleX == scale,
                "every label must be laid out at the scale under test");
            labels.Where(IsClipped).Select(Describe).Distinct().Should().BeEmpty();
        });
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

    // WPF records a layout clip on an element whose content needs more room than it was given.
    // Half a device-independent pixel allows for snapping.
    private static bool IsClipped(TextBlock label)
        => LayoutInformation.GetLayoutClip(label) is { } clip
            && (label.ActualWidth - clip.Bounds.Width > 0.5 || label.ActualHeight - clip.Bounds.Height > 0.5);

    private static string Describe(TextBlock label)
    {
        var clip = LayoutInformation.GetLayoutClip(label)!.Bounds;
        var owner = label.Name;
        for (DependencyObject? parent = label; owner.Length == 0 && parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            owner = (parent as FrameworkElement)?.Name ?? string.Empty;
        }

        return $"'{label.Text}' in {owner}: needs {label.ActualWidth:F1}x{label.ActualHeight:F1}, shows {clip.Width:F1}x{clip.Height:F1}";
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
