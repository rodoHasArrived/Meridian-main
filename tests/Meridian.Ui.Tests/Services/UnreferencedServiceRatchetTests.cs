using System.Text.RegularExpressions;
using FluentAssertions;

namespace Meridian.Ui.Tests.Services;

/// <summary>
/// Fails when a service class in <c>Meridian.Ui.Services</c> is named by no other source file, so
/// a desktop service cannot stay in the library with only its own tests using it.
/// <para>
/// The check is textual: a same-named type elsewhere counts as a use. It is a tripwire, not a
/// proof that a listed service is reachable. See the 2026-12-25 pass in
/// <c>docs/engineering/dead-code-inventory.md</c>.
/// </para>
/// </summary>
public sealed class UnreferencedServiceRatchetTests
{
    private const string LibraryPath = "src/Meridian.Ui.Services/";

    /// <summary>Services no other source file names, each with the reason it stays.</summary>
    private static readonly Dictionary<string, string> KnownUnreferenced = new(StringComparer.Ordinal)
    {
        ["DataSamplingService"] = "The WPF data sampling page is not connected yet; this is its client for /api/sampling.",
        ["EventReplayService"] = "The WPF replay page is disabled until it is connected; this is its client for /api/replay.",
        ["TradingCalendarService"] = "Used by DataCompletenessService in the same file.",
    };

    [Fact]
    public void EveryDesktopService_IsNamedByAnotherSourceFile()
    {
        var root = FindRepositoryRoot();
        var words = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var declarations = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var file in EnumerateSource(root))
        {
            var path = Path.GetRelativePath(root, file).Replace('\\', '/');
            var code = Regex.Replace(File.ReadAllText(file), @"^\s*//.*$", string.Empty, RegexOptions.Multiline);
            words[path] = Regex.Matches(code, @"\w+Service\b").Select(match => match.Value).ToHashSet(StringComparer.Ordinal);
            if (!path.StartsWith(LibraryPath, StringComparison.Ordinal))
                continue;

            foreach (Match match in Regex.Matches(code, @"^\s*(?:public|internal)(?: \w+)* class (\w+Service)\b", RegexOptions.Multiline))
            {
                if (!declarations.TryGetValue(match.Groups[1].Value, out var files))
                    declarations[match.Groups[1].Value] = files = new HashSet<string>(StringComparer.Ordinal);
                files.Add(path);
            }
        }

        declarations.Should().HaveCountGreaterThan(30, "the scan must find the library's services");
        var unreferenced = declarations
            .Where(service => !words.Any(file => !service.Value.Contains(file.Key) && file.Value.Contains(service.Key)))
            .Select(service => service.Key);

        unreferenced.Should().BeEquivalentTo(
            KnownUnreferenced.Keys,
            "a service only its own tests use should be connected or removed, and a listed service that is now used or gone should leave the list");
    }

    private static IEnumerable<string> EnumerateSource(string root) =>
        Directory.EnumerateDirectories(Path.Combine(root, "src"), "Meridian*")
            .Where(project => !project.EndsWith("Meridian.Ui", StringComparison.Ordinal))
            .SelectMany(project => Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories))
            .Where(file => file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".xaml", StringComparison.Ordinal))
            .Where(file => !file.Replace('\\', '/').Contains("/obj/", StringComparison.Ordinal)
                && !file.Replace('\\', '/').Contains("/bin/", StringComparison.Ordinal));

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
            directory = directory.Parent;
        directory.Should().NotBeNull("the source scan runs from the repository");
        return directory!.FullName;
    }
}
