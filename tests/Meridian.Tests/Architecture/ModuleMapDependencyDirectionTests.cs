using System.Xml.Linq;
using Xunit;

namespace Meridian.Tests.Architecture;

/// <summary>
/// Holds the dependency directions stated under "Boundary Checks" in
/// docs/architecture/module-map.md. The declared project graph is read from the project
/// files, so the whole solution is checked in milliseconds and conditional references count.
/// <see cref="ProjectReferenceGraph"/> remains the evaluated guard for the boundaries where
/// imported or property-driven references matter.
/// </summary>
public sealed class ModuleMapDependencyDirectionTests
{
    internal static IReadOnlyList<string> UiProjects { get; } = ["Meridian", "Meridian.Ui.Shared", "Meridian.Ui.Services", "Meridian.Wpf"];

    private static readonly Lazy<IReadOnlyDictionary<string, string[]>> DeclaredReferences = new(ReadDeclaredReferences);

    // "Domain, core, storage, providers, execution, strategy, and backtesting projects must not
    // depend on UI projects."
    [Theory]
    [InlineData("Meridian.Domain")]
    [InlineData("Meridian.Core")]
    [InlineData("Meridian.Storage")]
    [InlineData("Meridian.Storage.Accounting")]
    [InlineData("Meridian.Infrastructure")]
    [InlineData("Meridian.ProviderSdk")]
    [InlineData("Meridian.Execution")]
    [InlineData("Meridian.Execution.Sdk")]
    [InlineData("Meridian.Strategies")]
    [InlineData("Meridian.Backtesting")]
    [InlineData("Meridian.Backtesting.Sdk")]
    public void LowerLayerProject_DoesNotReachAUiProject(string project)
        => AssertUnreachable(project, UiProjects);

    [Theory]
    [InlineData("Debug")]
    [InlineData("Release")]
    public async Task EvaluatedProjects_AreAcyclicAndOnlyUiProjectsReachTheUi(string configuration)
    {
        var source = ProjectReferenceGraph.SourceDirectory;
        foreach (var ui in UiProjects)
            Assert.Contains(ui, DeclaredReferences.Value.Keys);

        await AssertProjectBoundariesAsync(SourceProjects(source), configuration);
    }

    internal static Task AssertProjectBoundariesAsync(IEnumerable<string> projects, string configuration)
    {
        static bool IsUi(string file) =>
            UiProjects.Contains(Path.GetFileNameWithoutExtension(file), StringComparer.OrdinalIgnoreCase);

        return ProjectReferenceGraph.AssertAcyclicAsync(projects, configuration, path =>
        {
            if (path.Count > 1 && IsUi(path[^1]))
            {
                Assert.True(IsUi(path[^2]), $"Forbidden workstation dependency ({configuration}): " +
                    string.Join(" -> ", path.Select(Path.GetFileNameWithoutExtension)));
            }
        });
    }

    // "Execution and Backtesting have no Application project reference."
    [Theory]
    [InlineData("Meridian.Execution")]
    [InlineData("Meridian.Backtesting")]
    public void ExecutionAndBacktesting_DoNotReachApplication(string project)
        => AssertUnreachable(project, ["Meridian.Application"]);

    // Meridian.Contracts.Workflows exists so that changing a workflow contract leaves these projects
    // compiled. One reference, direct or through another project, takes that away for the project
    // and everything above it.
    [Theory]
    [InlineData("Meridian.Contracts")]
    [InlineData("Meridian.ProviderSdk")]
    [InlineData("Meridian.Domain")]
    [InlineData("Meridian.Core")]
    [InlineData("Meridian.Storage")]
    [InlineData("Meridian.Infrastructure")]
    [InlineData("Meridian.Ledger")]
    [InlineData("Meridian.FSharp")]
    [InlineData("Meridian.FSharp.Ledger")]
    [InlineData("Meridian.Execution.Sdk")]
    public void LowerLayerProject_DoesNotReachWorkflowContracts(string project)
        => AssertUnreachable(project, ["Meridian.Contracts.Workflows"]);

    [Fact]
    public void Traversal_FollowsTransitiveReferences()
    {
        // Positive control: without it, a parser that reads no references passes every rule above.
        Assert.Contains("Meridian.Application", DeclaredReferences.Value["Meridian.Ui.Shared"]);
        Assert.NotNull(FindPath("Meridian.Wpf", ["Meridian.Contracts"]));
        var path = FindPath("Meridian.Ui.Shared", ["Meridian.Ledger"]);
        Assert.NotNull(path);
        Assert.True(path.Count >= 2);
    }

    private static void AssertUnreachable(string project, IReadOnlyCollection<string> forbidden)
    {
        Assert.True(DeclaredReferences.Value.ContainsKey(project), $"src/{project} has no project file; update this guard and module-map.md together.");
        var path = FindPath(project, forbidden);
        Assert.True(
            path is null,
            $"{project} must not depend on {string.Join(" or ", forbidden)} (docs/architecture/module-map.md, Boundary Checks): " +
            string.Join(" -> ", path ?? []));
    }

    private static IReadOnlyList<string>? FindPath(string source, IReadOnlyCollection<string> forbidden)
    {
        var graph = DeclaredReferences.Value;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { source };
        var pending = new Queue<string[]>();
        pending.Enqueue([source]);
        while (pending.TryDequeue(out var path))
        {
            foreach (var reference in graph.GetValueOrDefault(path[^1], []))
            {
                string[] next = [.. path, reference];
                if (forbidden.Contains(reference, StringComparer.OrdinalIgnoreCase))
                {
                    return next;
                }

                if (visited.Add(reference))
                {
                    pending.Enqueue(next);
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> SourceProjects(string source)
    {
        // Every source project file sits directly in src/<Project>/; a recursive walk would
        // only add the dashboard's node_modules and build output.
        return Directory.EnumerateDirectories(source)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.*proj", SearchOption.TopDirectoryOnly))
            .Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyDictionary<string, string[]> ReadDeclaredReferences()
    {
        return SourceProjects(ProjectReferenceGraph.SourceDirectory).ToDictionary(
            path => Path.GetFileNameWithoutExtension(path),
            path => XDocument.Load(path).Descendants()
                .Where(element => element.Name.LocalName == "ProjectReference")
                .Select(element => (string?)element.Attribute("Include"))
                .Where(include => !string.IsNullOrWhiteSpace(include))
                // Project files use backslashes, which are not separators on POSIX hosts.
                .Select(include => Path.GetFileNameWithoutExtension(include!.Replace('\\', '/')))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            StringComparer.OrdinalIgnoreCase);
    }
}
