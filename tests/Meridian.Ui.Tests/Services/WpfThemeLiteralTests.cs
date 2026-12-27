using System.Text.RegularExpressions;
using FluentAssertions;

namespace Meridian.Ui.Tests.Services;

/// <summary>
/// Keeps desktop colours and fonts in the theme: XAML outside <c>Styles/</c> uses theme resources,
/// and C# uses <c>BrushRegistry</c> or a theme resource lookup.
/// </summary>
public sealed class WpfThemeLiteralTests
{
    private static readonly Dictionary<string, string> AllowedCSharpFiles = new(StringComparer.Ordinal)
    {
        ["Models/SymbolsModels.cs"] = "default colour tag, stored with the user's watchlist",
        ["Services/WatchlistService.cs"] = "colour tags of the starter watchlists, stored as user data",
        ["Views/CreateWatchlistDialog.cs"] = "swatches the user picks a watchlist colour tag from",
        ["Views/EditWatchlistDialog.cs"] = "swatches the user picks a watchlist colour tag from",
    };

    private static readonly Regex CSharpLiteral = new(
        @"Color\.From(?:Rgb|Argb)\(\s*(?:0x|\d)|""#(?:[0-9A-Fa-f]{8}|[0-9A-Fa-f]{6})""|new (?:[\w.]+\.)?FontFamily\(\s*""[^""]*(?:Segoe UI|Consolas|Cascadia)",
        RegexOptions.CultureInvariant);

    private static readonly Regex XamlLiteral = new(
        @"""#(?:[0-9A-Fa-f]{8}|[0-9A-Fa-f]{6})""|FontFamily=""[^""{]",
        RegexOptions.CultureInvariant);

    [Theory]
    [InlineData("*.cs")]
    [InlineData("*.xaml")]
    public void DesktopSources_ShouldTakeColoursAndFontsFromTheTheme(string pattern)
    {
        var root = FindDesktopRoot();
        var literal = pattern == "*.cs" ? CSharpLiteral : XamlLiteral;
        var files = Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.StartsWith("obj/", StringComparison.Ordinal)
                && !path.StartsWith("bin/", StringComparison.Ordinal)
                && !path.StartsWith("Styles/", StringComparison.Ordinal)
                && !AllowedCSharpFiles.ContainsKey(path))
            .ToList();
        files.Should().NotBeEmpty();

        var violations = files.SelectMany(path => File.ReadLines(Path.Combine(root, path))
            .Select((line, index) => (line, location: $"{path}:{index + 1}"))
            .Where(entry => literal.IsMatch(entry.line))
            .Select(entry => entry.location));

        violations.Should().BeEmpty("colours and fonts belong in Styles/, or in BrushRegistry for C#");
    }

    [Fact]
    public void AllowedFiles_ShouldStillNeedTheirException()
    {
        var root = FindDesktopRoot();
        foreach (var (path, reason) in AllowedCSharpFiles)
            CSharpLiteral.IsMatch(File.ReadAllText(Path.Combine(root, path))).Should().BeTrue($"{path} is listed for: {reason}");
    }

    private static string FindDesktopRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
            directory = directory.Parent;
        directory.Should().NotBeNull("the source-contract test runs from the repository");
        return Path.Combine(directory!.FullName, "src", "Meridian.Wpf");
    }
}
