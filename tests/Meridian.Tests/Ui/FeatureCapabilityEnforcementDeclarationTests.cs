using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using Meridian.Core.Config;

namespace Meridian.Tests.Ui;

/// <summary>
/// Each declared feature capability says which workstation surfaces read its switch, and Settings,
/// the API and the MCP tool tell operators and agents that a switch nobody reads changes nothing.
/// That only helps while the declaration matches the surfaces' source, so these tests compare the
/// two: a surface that starts (or stops) reading a key must update the catalog in the same change.
/// </summary>
public sealed class FeatureCapabilityEnforcementDeclarationTests
{
    [Fact]
    public void BrowserWorkstation_ReadsExactlyTheCapabilitiesDeclaredAsBrowserEnforced()
    {
        var dashboardSource = Path.Combine(FindRepositoryRoot(), "src", "Meridian.Ui", "dashboard", "src");
        var files = Directory.EnumerateFiles(dashboardSource, "*.*", SearchOption.AllDirectories)
            .Where(static file => file.EndsWith(".ts", StringComparison.Ordinal) || file.EndsWith(".tsx", StringComparison.Ordinal))
            .Where(file => IsProductSource(Path.GetRelativePath(dashboardSource, file).Replace('\\', '/')));

        var referenced = FindReferencedKeys(files, includeCatalogConstants: false);

        referenced.Should().BeEquivalentTo(
            DeclaredKeys(FeatureCapabilitySurfaces.BrowserWorkstation),
            "the browser workstation must read every capability declared as browser-enforced, and declare every one it reads");
    }

    [Fact]
    public void WpfWorkstation_ReadsExactlyTheCapabilitiesDeclaredAsDesktopEnforced()
    {
        var wpfSource = Path.Combine(FindRepositoryRoot(), "src", "Meridian.Wpf");
        var files = Directory.EnumerateFiles(wpfSource, "*.*", SearchOption.AllDirectories)
            .Where(static file => file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".xaml", StringComparison.Ordinal))
            .Where(static file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

        var referenced = FindReferencedKeys(files, includeCatalogConstants: true);

        referenced.Should().BeEquivalentTo(
            DeclaredKeys(FeatureCapabilitySurfaces.WpfWorkstation),
            "the desktop workstation must read every capability declared as desktop-enforced, and declare every one it reads");
    }

    [Fact]
    public void EverySwitchableCapability_ThatNoSurfaceFullyReads_ExplainsTheGap()
    {
        foreach (var descriptor in FeatureCapabilityCatalog.All.Where(static item => !item.IsPermanent))
        {
            var gap = FeatureCapabilityResolver.DescribeEnforcementGap(descriptor);
            if ((descriptor.EnforcedBy & FeatureCapabilityResolver.AllSurfaces) == FeatureCapabilityResolver.AllSurfaces)
            {
                gap.Should().BeNull(descriptor.CapabilityKey);
            }
            else
            {
                gap.Should().NotBeNullOrWhiteSpace(descriptor.CapabilityKey);
            }
        }
    }

    private static bool IsProductSource(string relativePath) =>
        !relativePath.Contains(".test.", StringComparison.Ordinal)
        && !relativePath.StartsWith("dev/", StringComparison.Ordinal)
        && !relativePath.StartsWith("test/", StringComparison.Ordinal)
        && !relativePath.EndsWith("dev-fixtures.ts", StringComparison.Ordinal);

    private static string[] DeclaredKeys(FeatureCapabilitySurfaces surface) =>
        FeatureCapabilityCatalog.All
            .Where(descriptor => descriptor.EnforcedBy.HasFlag(surface))
            .Select(static descriptor => descriptor.CapabilityKey)
            .ToArray();

    private static HashSet<string> FindReferencedKeys(IEnumerable<string> files, bool includeCatalogConstants)
    {
        var keys = FeatureCapabilityCatalog.All.Select(static descriptor => descriptor.CapabilityKey).ToArray();
        var constants = typeof(FeatureCapabilityCatalog)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static field => field.IsLiteral && field.FieldType == typeof(string))
            .ToDictionary(static field => field.Name, static field => (string)field.GetRawConstantValue()!, StringComparer.Ordinal);
        var constantReference = new Regex(@"FeatureCapabilityCatalog\.(\w+)", RegexOptions.CultureInvariant);

        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (var key in keys)
            {
                if (text.Contains($"\"{key}\"", StringComparison.Ordinal)
                    || text.Contains($"'{key}'", StringComparison.Ordinal)
                    || text.Contains($"`{key}`", StringComparison.Ordinal))
                {
                    referenced.Add(key);
                }
            }

            if (!includeCatalogConstants)
            {
                continue;
            }

            foreach (Match match in constantReference.Matches(text))
            {
                if (constants.TryGetValue(match.Groups[1].Value, out var key))
                {
                    referenced.Add(key);
                }
            }
        }

        return referenced;
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json")))
            root = root.Parent;
        root.Should().NotBeNull("the workstation source belongs to this repository");
        return root!.FullName;
    }
}
