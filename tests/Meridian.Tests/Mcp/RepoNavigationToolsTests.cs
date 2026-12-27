using System.Text.Json;
using FluentAssertions;
using Meridian.Mcp.Resources;
using Meridian.Mcp.Services;
using Meridian.Mcp.Tools;
using Xunit;

namespace Meridian.Tests.Mcp;

/// <summary>
/// Navigation tools answer only from the committed dataset: scored like
/// <c>build/scripts/ai/context_budget.py</c>, explicit when nothing matches or the dataset is
/// missing or corrupt, and never fabricating projects or edges.
/// </summary>
public sealed class RepoNavigationToolsTests : IDisposable
{
    private const string Dataset = """
    {
      "generatedAt": "2026-01-02T03:04:05Z",
      "subsystems": [
        { "id": "ledger", "title": "Ledger", "summary": "Books.", "projects": ["Meridian.Ledger"],
          "projectPaths": ["src/Meridian.Ledger", ".github/agents"], "keyContracts": ["src/Meridian.Ledger/ILedger.cs"],
          "keywords": ["ledger", "journal"] },
        { "id": "providers", "title": "Providers", "summary": "Data in.", "projects": ["Meridian.Infrastructure"],
          "projectPaths": ["src/Meridian.Infrastructure"], "keywords": ["provider", "backfill"] }
      ],
      "projects": [
        { "name": "Meridian.Ledger", "path": "src/Meridian.Ledger", "summary": "Double-entry ledger.",
          "entrypoints": ["src/Meridian.Ledger/Ledger.cs"], "keyContracts": ["src/Meridian.Ledger/ILedger.cs"] }
      ],
      "projectIndex": [
        { "name": "Meridian.Ledger", "path": "src/Meridian.Ledger" },
        { "name": "Meridian.Contracts", "path": "src/Meridian.Contracts" },
        { "name": "Meridian.Infrastructure", "path": "src/Meridian.Infrastructure" }
      ],
      "documents": [
        { "path": "docs/ledger.md", "whenToConsult": "Posting rules.", "keywords": ["ledger", "posting"] }
      ],
      "symbols": [ { "name": "ILedger", "path": "src/Meridian.Ledger/ILedger.cs", "project": "Meridian.Ledger" } ],
      "taskRoutes": [
        { "id": "provider-work", "title": "Provider work", "keywords": ["provider", "rate limit"], "subsystems": ["providers"],
          "startProjects": ["Meridian.Infrastructure"], "authoritativeDocs": ["docs/providers.md"],
          "recommendedSkill": "meridian-provider-builder" },
        { "id": "ledger-work", "title": "Ledger work", "keywords": ["journal"], "subsystems": ["ledger"],
          "startProjects": ["Meridian.Ledger"], "authoritativeDocs": ["docs/ledger.md"], "recommendedSkill": "meridian-accounting" }
      ],
      "dependencies": [
        { "from": "Meridian.Ledger", "to": "Meridian.Contracts" },
        { "from": "Meridian.Infrastructure", "to": "Meridian.Contracts" }
      ]
    }
    """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-nav-{Guid.NewGuid():N}");
    private readonly RepoNavigationCatalog _catalog;
    private readonly RepoNavigationTools _tools;

    public RepoNavigationToolsTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "Meridian.sln"), string.Empty);
        _catalog = new RepoNavigationCatalog(new RepoPathService(_root));
        _tools = new RepoNavigationTools(_catalog);
        WriteDataset(Dataset);
    }

    [Fact]
    public void RouteTask_PicksTheRouteWhoseKeywordsMatch_AndNamesItsSkillDocsAndSource()
    {
        var result = _tools.RouteTask("Add a rate limit to the backfill provider");

        result.Should().Contain("**Subsystem:** Providers (`providers`, score 6)")
            .And.Contain("**Route:** Provider work (`provider-work`, score 11)")
            .And.Contain("docs/providers.md")
            .And.Contain("`meridian-provider-builder`")
            .And.Contain("generated 2026-01-02T03:04:05Z")
            .And.NotContain("ledger-work");
    }

    [Fact]
    public void RouteTask_TargetFileInsideASubsystemOutweighsAKeyword()
    {
        // "provider" alone scores Providers 3; a touched ledger file scores Ledger 15.
        var result = _tools.RouteTask("provider note", ["./src/Meridian.Ledger/Posting.cs"]);

        result.Should().Contain("**Subsystem:** Ledger (`ledger`, score 15)");
    }

    [Fact]
    public void RouteTask_EquivalentDotDirectoryPathsScoreOnce()
    {
        var result = _tools.RouteTask("check context",
            [".github/agents/review.md", @".\.github\agents\review.md", "/.github/agents/review.md"]);

        result.Should().Contain("**Subsystem:** Ledger (`ledger`, score 15)");
    }

    [Fact]
    public void RouteTask_InvalidPathsAndSiblingPrefixesDoNotScore()
    {
        var result = _tools.RouteTask("check context",
            ["src/Meridian.Ledger.Other/file.cs", "src/Meridian.Ledger/../file.cs",
                @"C:\src\Meridian.Ledger\file.cs", "//src/Meridian.Ledger/file.cs"]);

        result.Should().Contain("No subsystem or task route matched");
    }

    [Fact]
    public void RouteTask_NoMatch_SaysSoInsteadOfGuessing()
    {
        var result = _tools.RouteTask("paint the bikeshed");

        result.Should().Contain("No subsystem or task route matched").And.NotContain("**Route:**");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Tools_RejectBlankInput(string input)
    {
        _tools.RouteTask(input).Should().Contain("required");
        _tools.FindSubsystem(input).Should().Contain("required");
        _tools.FindEntrypoints(input).Should().Contain("required");
        _tools.FindRelatedProjects(input).Should().Contain("required");
        _tools.FindAuthoritativeDocs(input).Should().Contain("required");
    }

    [Fact]
    public void Tools_RejectOversizedInput_AndTooManyTargetFiles()
    {
        var huge = new string('x', RepoNavigationTools.MaxQueryLength + 1);

        _tools.RouteTask(huge).Should().Contain("the limit is 2000");
        _tools.RouteTask("ledger", Enumerable.Repeat("src/a.cs", 51).ToArray()).Should().Contain("at most 50");
    }

    [Fact]
    public void FindRelatedProjects_ReportsReferencesAndConsumersFromTheGraphOnly()
    {
        var contracts = _tools.FindRelatedProjects("meridian.contracts");

        contracts.Should().Contain("Referenced by (2)")
            .And.Contain("- Meridian.Infrastructure").And.Contain("- Meridian.Ledger");
        _tools.FindRelatedProjects("Meridian.Imaginary").Should().Contain("not in the navigation dataset")
            .And.Contain("no dependency edges were inferred");
    }

    [Fact]
    public void FindEntrypoints_DistinguishesCuratedIndexedAndUnknownProjects()
    {
        _tools.FindEntrypoints("Meridian.Ledger").Should().Contain("src/Meridian.Ledger/Ledger.cs")
            .And.Contain("ILedger — src/Meridian.Ledger/ILedger.cs");
        _tools.FindEntrypoints("Meridian.Contracts").Should().Contain("has no curated entrypoints");
        _tools.FindEntrypoints("Nope").Should().Contain("is not in the navigation dataset");
    }

    [Fact]
    public void FindSubsystemAndDocs_ReturnMatchesOrListKnownIds()
    {
        _tools.FindSubsystem("journal entries").Should().Contain("### Ledger (`ledger`, score 3)").And.NotContain("Providers");
        _tools.FindSubsystem("weather").Should().Contain("Known subsystems: `ledger`, `providers`");
        _tools.FindAuthoritativeDocs("ledger posting").Should().Contain("`docs/ledger.md` — Posting rules. (score 2)");
        _tools.FindAuthoritativeDocs("ledgerwood reposting").Should().Contain("Start from `docs/README.md`");
        _tools.FindAuthoritativeDocs("weather").Should().Contain("Start from `docs/README.md`");
    }

    [Fact]
    public void MissingOrCorruptDataset_IsReportedAndNoAnswerIsProduced()
    {
        WriteDataset("{ not json");
        _tools.RouteTask("ledger").Should().Contain("is not valid JSON").And.Contain("no navigation answer was produced");

        File.Delete(_catalog.FullPath);
        _tools.FindSubsystem("ledger").Should().Contain("was not found")
            .And.Contain("docs/ai/navigation/README.md#refreshing-the-repo-map");
        new RepoNavigationResources(_catalog).GetCatalog().Should().Contain("was not found");
    }

    [Fact]
    public void Catalog_ReloadsWhenTheDatasetIsRegenerated()
    {
        _tools.FindSubsystem("ledger").Should().Contain("Ledger");

        WriteDataset(Dataset.Replace("\"title\": \"Ledger\"", "\"title\": \"General Ledger\""));
        File.SetLastWriteTimeUtc(_catalog.FullPath, DateTime.UtcNow.AddMinutes(1));

        _tools.FindSubsystem("ledger").Should().Contain("### General Ledger");
    }

    [Fact]
    public void Catalog_ElementsReadBeforeARegeneration_StayReadableAfterIt()
    {
        // A tool call that is still formatting its answer holds elements of the dataset it loaded.
        // A regenerated file must not invalidate them underneath it.
        _catalog.TryLoad(out var before, out _).Should().BeTrue();
        var subsystems = RepoNavigationCatalog.Items(before, "subsystems");

        WriteDataset(Dataset.Replace("\"title\": \"Ledger\"", "\"title\": \"General Ledger\""));
        File.SetLastWriteTimeUtc(_catalog.FullPath, DateTime.UtcNow.AddMinutes(1));
        _catalog.TryLoad(out var after, out _).Should().BeTrue();

        subsystems.Select(subsystem => RepoNavigationCatalog.Text(subsystem, "title")).Should().Equal("Ledger", "Providers");
        RepoNavigationCatalog.Items(after, "subsystems").Select(subsystem => RepoNavigationCatalog.Text(subsystem, "title"))
            .Should().Equal("General Ledger", "Providers");
    }

    [Fact]
    public void Tools_HonorCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => _tools.RouteTask("ledger", ct: cts.Token);

        act.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public void QuickStart_ListsEveryRouteWithItsSkill()
    {
        var quickStart = new RepoNavigationResources(_catalog).GetQuickStart();

        quickStart.Should().Contain("| `provider-work` | Meridian.Infrastructure | docs/providers.md | meridian-provider-builder |")
            .And.Contain("| `ledger-work` | Meridian.Ledger | docs/ledger.md | meridian-accounting |");
    }

    [Fact]
    public void RouteTask_PrintsStartSymbolsAndStartPathsFromTheCommittedCatalog()
    {
        // Start symbols are objects in the catalog; reading them as strings printed none of them.
        ToolsForCommittedCatalog().RouteTask("fix order routing in the paper trading gateway")
            .Should().Contain("**Start symbols:**")
            .And.Contain("`IOrderGateway` (`src/Meridian.Execution/Interfaces/IOrderGateway.cs`)");

        ToolsForCommittedCatalog().RouteTask("security master identifier resolution")
            .Should().Contain("**Start paths:**").And.Contain("`src/Meridian.Application/SecurityMaster`");
    }

    [Fact]
    public void RouteTask_DoesNotPickARouteOnASharedSubsystemAlone()
    {
        // Both routes claim the ledger subsystem. With no keyword and no target file under a
        // route's start project, the first declared one must not win by position.
        WriteDataset("""
            {
              "generatedAt": "2026-12-01T00:00:00Z",
              "subsystems": [ { "id": "ledger", "title": "Ledger", "projectPaths": ["src/A", "src/B"], "keywords": ["ledger"] } ],
              "projects": [ { "name": "A", "path": "src/A" }, { "name": "B", "path": "src/B" } ],
              "taskRoutes": [
                { "id": "first", "title": "First", "keywords": ["journal"], "subsystems": ["ledger"], "startProjects": ["A"] },
                { "id": "second", "title": "Second", "keywords": ["accrual"], "subsystems": ["ledger"], "startProjects": ["B"],
                  "startPaths": ["src/A/Lending"] }
              ]
            }
            """);

        _tools.RouteTask("ledger cleanup").Should().Contain("`ledger`").And.Contain("No task route matched").And.NotContain("**Route:**");
        _tools.RouteTask("cleanup", ["src/B/File.cs"]).Should().Contain("(`second`, score 5)").And.NotContain("`first`");
        _tools.RouteTask("cleanup", ["src/A/File.cs"]).Should().Contain("(`first`, score 5)");
        // A start path names the owning folder inside a project another route starts from.
        _tools.RouteTask("cleanup", ["src/A/Lending/Loan.cs"]).Should().Contain("(`second`, score 9)").And.Contain("`first` (5)");
    }

    public static TheoryData<string, string[], string?, int?, string?, int?> CommittedRoutingCases()
    {
        var fixture = Path.Combine(McpGuidanceDriftTests.FindRealRepoRoot(),
            "tests", "scripts", "fixtures", "ai-navigation-routing.json");
        using var document = JsonDocument.Parse(File.ReadAllText(fixture));
        var cases = new TheoryData<string, string[], string?, int?, string?, int?>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var targets = item.TryGetProperty("targetFiles", out var files)
                ? files.EnumerateArray().Select(file => file.GetString()!).ToArray()
                : [];
            cases.Add(item.GetProperty("task").GetString()!, targets,
                item.GetProperty("subsystem").GetString(), ReadScore(item, "subsystemScore"),
                item.GetProperty("route").GetString(), ReadScore(item, "routeScore"));
        }
        return cases;
    }

    private static int? ReadScore(JsonElement row, string name) =>
        row.GetProperty(name) is { ValueKind: JsonValueKind.Number } score ? score.GetInt32() : null;

    [Theory]
    [MemberData(nameof(CommittedRoutingCases))]
    public void CommittedDataset_AgreesWithThePythonTaskContextRouting(
        string task, string[] targetFiles, string? subsystem, int? subsystemScore, string? route, int? routeScore)
    {
        var result = ToolsForCommittedCatalog().RouteTask(task, targetFiles);

        // A route can match on its own keywords when no subsystem does (CI, docs and test tasks).
        if (subsystem is null && route is null)
            result.Should().Contain("No subsystem or task route matched").And.NotContain("**Subsystem:**");
        else if (subsystem is null)
            result.Should().NotContain("**Subsystem:**").And.NotContain("No subsystem or task route matched");
        else
            result.Should().MatchRegex($@"\*\*Subsystem:\*\* [^\r\n]+ \(`{subsystem}`, score {subsystemScore}\)");
        if (route is null)
            result.Should().NotContain("**Route:**");
        else
            result.Should().MatchRegex($@"\*\*Route:\*\* [^\r\n]+ \(`{route}`, score {routeScore}\)");
    }

    [Fact]
    public void CommittedDataset_ListsConsumersOfMeridianContracts() =>
        ToolsForCommittedCatalog().FindRelatedProjects("Meridian.Contracts")
            .Should().Contain("Referenced by").And.NotContain("Referenced by (0)");

    private static RepoNavigationTools ToolsForCommittedCatalog() =>
        new(new RepoNavigationCatalog(new RepoPathService(McpGuidanceDriftTests.FindRealRepoRoot())));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private void WriteDataset(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_catalog.FullPath)!);
        File.WriteAllText(_catalog.FullPath, json);
    }
}
