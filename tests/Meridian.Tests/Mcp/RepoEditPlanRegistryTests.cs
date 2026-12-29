using FluentAssertions;
using Meridian.Mcp.Services;
using Xunit;

namespace Meridian.Tests.Mcp;

/// <summary>
/// Covers the preview record that <c>apply_repo_edit</c> checks before it runs the edit tool.
/// </summary>
public sealed class RepoEditPlanRegistryTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("meridian-plan-registry-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void TryConsume_RecordedUnchangedPlan_IsAcceptedOnce()
    {
        var registry = new RepoEditPlanRegistry();
        var plan = WritePlan("plan.json", """{"files":[]}""");
        registry.Record(plan);

        registry.TryConsume(plan).Should().Be(PlanCheck.Accepted);
        registry.TryConsume(plan).Should().Be(PlanCheck.NotPreviewed, "a plan applies once");
    }

    [Fact]
    public void TryConsume_UnrecordedPlan_IsNotPreviewed()
    {
        var registry = new RepoEditPlanRegistry();
        var plan = WritePlan("hand-written.json", """{"files":[]}""");

        registry.TryConsume(plan).Should().Be(PlanCheck.NotPreviewed);
    }

    [Fact]
    public void TryConsume_PlanChangedAfterRecord_IsRefusedAndStaysRefused()
    {
        var registry = new RepoEditPlanRegistry();
        var plan = WritePlan("plan.json", """{"files":[]}""");
        registry.Record(plan);
        File.WriteAllText(plan, """{"files":[{"path":"../victim.txt"}]}""");

        registry.TryConsume(plan).Should().Be(PlanCheck.ChangedSincePreview);
        registry.TryConsume(plan).Should().Be(PlanCheck.ChangedSincePreview);
    }

    [Fact]
    public void TryConsume_PlanRestoredToPreviewedContent_IsAccepted()
    {
        var registry = new RepoEditPlanRegistry();
        const string original = """{"files":[]}""";
        var plan = WritePlan("plan.json", original);
        registry.Record(plan);
        File.WriteAllText(plan, """{"files":[{"path":"x"}]}""");
        registry.TryConsume(plan).Should().Be(PlanCheck.ChangedSincePreview);

        File.WriteAllText(plan, original);

        registry.TryConsume(plan).Should().Be(PlanCheck.Accepted);
    }

    [Fact]
    public void TryConsume_EquivalentPathSpelling_MatchesRecord()
    {
        var registry = new RepoEditPlanRegistry();
        var plan = WritePlan("plan.json", """{"files":[]}""");
        registry.Record(plan);

        var spelledDifferently = Path.Combine(_directory, ".", "plan.json");

        registry.TryConsume(spelledDifferently).Should().Be(PlanCheck.Accepted);
    }

    private string WritePlan(string name, string content)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, content);
        return path;
    }
}
