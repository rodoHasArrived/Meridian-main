using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Markup;
using System.Xml.Linq;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.Views;

namespace Meridian.Wpf.Tests.Views;

public sealed class DesignSystemResourceTests
{
    [Theory]
    [InlineData("MeridianBodyFontFamily", "IBMPlexSans")]
    [InlineData("MeridianDisplayFontFamily", "IBMPlexSans")]
    [InlineData("MeridianDataFontFamily", "IBMPlexMono")]
    public void EmbeddedFamilies_ShouldResolveEveryAuthoredFaceWithoutInstalledFonts(string resourceKey, string filePrefix)
    {
        WpfTestThread.Run(() =>
        {
            var family = (FontFamily)System.Windows.Application.Current.FindResource(resourceKey);
            var faces = new[]
            {
                (FontStyles.Normal, FontWeights.Normal, "Regular"),
                (FontStyles.Italic, FontWeights.Normal, "Italic"),
                (FontStyles.Normal, FontWeights.Medium, "Medium"),
                (FontStyles.Normal, FontWeights.SemiBold, "SemiBold"),
                (FontStyles.Normal, FontWeights.Bold, "Bold")
            };

            foreach (var (style, weight, name) in faces)
            {
                var typeface = new Typeface(family, style, weight, FontStretches.Normal);
                typeface.TryGetGlyphTypeface(out var glyphs).Should().BeTrue($"{resourceKey} {name} must be embedded");
                glyphs!.FontUri.OriginalString.ToLowerInvariant().Should().EndWith($"{filePrefix}-{name}.ttf".ToLowerInvariant());
                glyphs.Weight.Should().Be(weight);
                glyphs.Style.Should().Be(style);
                glyphs.CharacterToGlyphMap.Should().ContainKeys('0', '9', '$', '\u2212');
            }
        });
    }

    [Fact]
    public void FontResourcesAndLicenses_ShouldMatchTheCanonicalExport()
    {
        WpfTestThread.Run(() =>
        {
            foreach (var family in new[] { "Mono", "Sans" })
            {
                foreach (var face in new[] { "Regular", "Italic", "Medium", "SemiBold", "Bold" })
                {
                    AssertEmbeddedCopyMatchesExport($"IBMPlex{family}-{face}.ttf");
                }

                AssertEmbeddedCopyMatchesExport($"OFL-IBMPlex{family}.txt");
            }
        });
    }

    [Theory]
    [InlineData("OFL-IBMPlexMono.txt")]
    [InlineData("OFL-IBMPlexSans.txt")]
    public void FontLicences_ShouldShipAsReadableFilesBesideTheApp(string filename)
    {
        // The desktop project copies its output, including these content files, into this test's output.
        var shipped = Path.Combine(AppContext.BaseDirectory, "licenses", filename);
        File.Exists(shipped).Should().BeTrue($"{filename} must ship as a file with the desktop app");
        File.ReadAllBytes(shipped).Should().Equal(
            File.ReadAllBytes(RunMatUiAutomationFacade.GetRepoFilePath($"Meridian Design System/assets/fonts/{filename}")));
    }

    [Fact]
    public void IndependentPage_ShouldSupplyBodyInheritanceAndPreserveDataAndSymbolFamilies()
    {
        WpfTestThread.Run(() =>
        {
            var body = (FontFamily)System.Windows.Application.Current.FindResource("MeridianBodyFontFamily");
            var data = (FontFamily)System.Windows.Application.Current.FindResource("MeridianDataFontFamily");
            var page = new KeyboardShortcutsPage();
            page.FontFamily.Should().Be(body);
            TextElement.GetFontFamily((DependencyObject)page.Content).Should().Be(body);

            var amount = new TextBlock
            {
                Text = "1,234.56",
                Style = (Style)System.Windows.Application.Current.FindResource("DataValueStyle")
            };
            var legacyMono = new TextBlock
            {
                Text = "1,234.56",
                Style = (Style)System.Windows.Application.Current.FindResource("MonoTextStyle")
            };
            amount.FontFamily.Should().Be(data);
            legacyMono.FontFamily.Should().Be(data);
            ((FontFamily)System.Windows.Application.Current.FindResource("SymbolThemeFontFamily")).Source.Should().Be("Segoe MDL2 Assets");
        });
    }

    [Fact]
    public void PrimaryControlAndEnvironmentRoles_ShouldKeepActionSelectionAndSimulationDistinct()
    {
        WpfTestThread.Run(() =>
        {
            var button = new Button
            {
                Content = "Review",
                Style = (Style)System.Windows.Application.Current.FindResource("PrimaryButtonStyle")
            };
            button.ApplyTemplate();
            var surface = (Border)button.Template.FindName("border", button);
            ((SolidColorBrush)surface.Background).Color.Should().Be(Color.FromRgb(0x29, 0x32, 0x3A));
            ((SolidColorBrush)button.Foreground).Color.Should().Be(Color.FromRgb(0xF5, 0xF3, 0xEE));
            BrushColor("FocusVisualPrimaryBrush").Should().Be(Color.FromRgb(0x2D, 0x6F, 0xB3));
            BrushColor("NavActiveBackgroundBrush").Should().Be(Color.FromRgb(0xE7, 0xED, 0xF2));
            BrushColor("SidebarActiveIndicatorBrush").Should().Be(Color.FromRgb(0xC5, 0x63, 0x43));
            BrushColor("ModePaperBrush").Should().Be(Color.FromRgb(0x5D, 0x72, 0x86));
            BrushColor("ModeLiveBrush").Should().Be(BrushColor("ErrorColorBrush"));
            BrushColor("ModeFixtureBrush").Should().Be(BrushColor("WarningColorBrush"));
            BrushColor("ChartPrimaryLineBrush").Should().Be(Color.FromRgb(0x29, 0x32, 0x3A));
        });
    }

    private static double ContrastRatio(Color first, Color second)
    {
        static double Linear(byte channel)
        {
            var value = channel / 255.0;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color color)
            => 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        var firstLuminance = Luminance(first);
        var secondLuminance = Luminance(second);
        return (Math.Max(firstLuminance, secondLuminance) + 0.05) / (Math.Min(firstLuminance, secondLuminance) + 0.05);
    }

    private static Color BrushColor(string key)
        => ((SolidColorBrush)System.Windows.Application.Current.FindResource(key)).Color;

    private static void AssertEmbeddedCopyMatchesExport(string filename)
    {
        var expected = File.ReadAllBytes(RunMatUiAutomationFacade.GetRepoFilePath($"Meridian Design System/assets/fonts/{filename}"));
        var resource = System.Windows.Application.GetResourceStream(new Uri($"pack://application:,,,/Meridian.Desktop;component/Assets/Fonts/{filename}"));
        resource.Should().NotBeNull($"{filename} must be embedded for offline desktop use");
        using var stream = resource!.Stream;
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        bytes.ToArray().Should().Equal(expected);
    }
}
