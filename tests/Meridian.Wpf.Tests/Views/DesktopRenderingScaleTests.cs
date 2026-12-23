using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.Views;
using Microsoft.Extensions.DependencyInjection;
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
            RunMatUiAutomationFacade.EnsureApplicationResources();
            using var services = (ServiceProvider)RunMatUiAutomationFacade.CreateMainPageServiceProvider();
            var navigation = NavigationService.Instance;
            navigation.ResetForTests();
            navigation.SetServiceProvider(services);
            var frame = new Frame { NavigationUIVisibility = NavigationUIVisibility.Hidden };
            var window = new Window { Width = width, Height = height, Content = frame, ShowInTaskbar = false };
            try
            {
                // Load in a real window first so Loaded handlers populate the page.
                window.Show();
                if (pageTag == "Shell")
                {
                    frame.Navigate(services.GetRequiredService<MainPage>());
                }
                else
                {
                    navigation.Initialize(frame);
                    navigation.NavigateTo(pageTag).Should().BeTrue($"{pageTag} must open");
                }

                RunMatUiAutomationFacade.DrainDispatcher();
                frame.Content.Should().BeAssignableTo<Page>();

                // A window takes the runner's display scale. Moving the loaded page under a root
                // with its own scale makes text shaping and pixel snapping use the scale under test.
                window.Content = null;
                var root = new Border { Background = Brushes.White };
                VisualTreeHelper.SetRootDpi(root, new DpiScale(scale, scale));
                root.Child = frame;
                var size = new Size(width, height);
                root.Measure(size);
                root.Arrange(new Rect(size));
                root.UpdateLayout();
                VisualTreeHelper.GetDpi(frame).DpiScaleX.Should().Be(scale, "the page must be laid out at the scale under test");

                Save(root, pageTag, scale, width, height);

                var labels = Descendants(frame).OfType<TextBlock>().Where(IsPlainLabel).ToArray();
                labels.Should().NotBeEmpty();
                labels.Where(IsClipped).Select(Describe).Distinct().Should().BeEmpty();
            }
            finally
            {
                window.Close();
                ((frame.Content as FrameworkElement)?.DataContext as IDisposable)?.Dispose();
                RunMatUiAutomationFacade.DrainDispatcher();
                navigation.ResetForTests();
            }
        });
    }

    // Trimmed labels show an ellipsis by design, and text inside a scroll viewport can be scrolled to.
    private static bool IsPlainLabel(TextBlock label)
        => label.Visibility == Visibility.Visible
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

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            foreach (var descendant in Descendants(VisualTreeHelper.GetChild(root, index)))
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
