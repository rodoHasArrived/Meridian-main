using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meridian.Rehearsal.Tests.Scenarios;

/// <summary>
/// Loads and validates rehearsal scenarios from <c>tests/fixtures/acceptance-rehearsal/scenarios/</c>.
/// A malformed scenario is a failure that names the file: a scenario that silently loads wrong
/// would produce evidence nobody asked for.
/// </summary>
public static class RehearsalScenarioLoader
{
    public const string SyntheticEvidenceLabel = "synthetic-verified";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static readonly Lazy<IReadOnlyList<RehearsalScenario>> Cache = new(() => LoadDirectory(FixtureDirectory()));

    public static IReadOnlyList<RehearsalScenario> LoadAll() => Cache.Value;

    public static RehearsalScenario Load(string scenarioId)
        => LoadAll().FirstOrDefault(s => string.Equals(s.Id, scenarioId, StringComparison.Ordinal))
           ?? throw new InvalidOperationException($"Rehearsal scenario '{scenarioId}' not found under '{FixtureDirectory()}'.");

    public static TheoryData<string> ScenarioIds()
    {
        var data = new TheoryData<string>();
        foreach (var scenario in LoadAll())
            data.Add(scenario.Id);
        return data;
    }

    /// <summary>Prefers fixtures copied beside the test binaries; falls back to the repository tree.</summary>
    public static string FixtureDirectory()
    {
        var copied = Path.Combine(AppContext.BaseDirectory, "fixtures", "acceptance-rehearsal", "scenarios");
        return Directory.Exists(copied)
            ? copied
            : Path.Combine(RepositoryRoot.Find(), "tests", "fixtures", "acceptance-rehearsal", "scenarios");
    }

    public static IReadOnlyList<RehearsalScenario> LoadDirectory(string directory)
    {
        if (!Directory.Exists(directory))
            throw new InvalidOperationException($"Rehearsal scenario directory not found: '{directory}'.");

        var scenarios = new List<RehearsalScenario>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").OrderBy(static p => p, StringComparer.Ordinal))
        {
            var scenario = Parse(File.ReadAllText(path), path);
            if (!seen.Add(scenario.Id))
                throw new InvalidOperationException($"Rehearsal scenario '{path}' duplicates id '{scenario.Id}'.");
            scenarios.Add(scenario);
        }

        return scenarios;
    }

    /// <summary>Parses and validates one scenario. <paramref name="path"/> names the file in every error.</summary>
    public static RehearsalScenario Parse(string json, string path)
    {
        RehearsalScenario? scenario;
        try
        {
            scenario = JsonSerializer.Deserialize<RehearsalScenario>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Rehearsal scenario '{path}' is not valid: {ex.Message}", ex);
        }

        if (scenario is null)
            throw new InvalidOperationException($"Rehearsal scenario '{path}' deserialized to null.");

        scenario = scenario with { SourceText = json, SourceDirectory = Path.GetDirectoryName(path) ?? string.Empty };
        Validate(scenario, path);
        return scenario;
    }

    private static void Validate(RehearsalScenario scenario, string path)
    {
        void Fail(string reason) => throw new InvalidOperationException($"Rehearsal scenario '{path}': {reason}");

        if (string.IsNullOrWhiteSpace(scenario.Id))
            Fail("id is blank.");
        var expectedId = Path.GetFileNameWithoutExtension(path);
        if (!string.Equals(scenario.Id, expectedId, StringComparison.Ordinal))
            Fail($"id '{scenario.Id}' does not match the file name '{expectedId}'.");
        if (string.IsNullOrWhiteSpace(scenario.Title))
            Fail("title is blank.");
        if (!string.Equals(scenario.EvidenceLabel, SyntheticEvidenceLabel, StringComparison.Ordinal))
            Fail($"evidenceLabel must be '{SyntheticEvidenceLabel}'; a rehearsal produces synthetic evidence only.");
        if (scenario.Clock is null)
            Fail("clock is missing.");
        if (scenario.Period is null || scenario.Period.To < scenario.Period.From)
            Fail("period is missing or ends before it starts.");
        if (scenario.Actors is null || scenario.Actors.Count == 0)
            Fail("declares no actors.");
        if (scenario.Steps is null || scenario.Steps.Count == 0)
            Fail("declares no steps.");
        if (scenario.Checkpoints is null)
            Fail("checkpoints is null.");

        foreach (var (actor, permissions) in scenario.Actors!)
        {
            if (string.IsNullOrWhiteSpace(actor) || permissions is null || permissions.Count == 0)
                Fail($"actor '{actor}' declares no permissions.");
        }

        var checkpointIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var checkpoint in scenario.Checkpoints!)
        {
            if (string.IsNullOrWhiteSpace(checkpoint.Id) || !checkpointIds.Add(checkpoint.Id))
                Fail($"checkpoint id '{checkpoint.Id}' is blank or duplicated.");
            if (checkpoint.Covers is null || checkpoint.Covers.Count == 0)
                Fail($"checkpoint '{checkpoint.Id}' covers no roadmap exit criterion.");
            foreach (var coverage in checkpoint.Covers!)
            {
                if (string.IsNullOrWhiteSpace(coverage.Item) || coverage.Criteria is null || coverage.Criteria.Count == 0
                    || coverage.Criteria.Any(static index => index < 1))
                {
                    Fail($"checkpoint '{checkpoint.Id}' has a coverage entry without an item or with a criterion index below 1.");
                }
            }

            if (checkpoint.Assert is null || checkpoint.Assert.Count == 0)
                Fail($"checkpoint '{checkpoint.Id}' asserts nothing.");
            foreach (var assertion in checkpoint.Assert!)
            {
                if (string.IsNullOrWhiteSpace(assertion.Path) || !assertion.Path.StartsWith('$'))
                    Fail($"checkpoint '{checkpoint.Id}' has an assertion path that does not start with '$'.");
                var operators = (assertion.EqualTo is null ? 0 : 1) + (assertion.Count is null ? 0 : 1)
                    + (assertion.Exists is null ? 0 : 1) + (assertion.Absent is null ? 0 : 1);
                if (operators != 1)
                    Fail($"checkpoint '{checkpoint.Id}' assertion on '{assertion.Path}' must set exactly one of equals, count, exists, absent.");
                if (assertion.Exists is false || assertion.Absent is false)
                    Fail($"checkpoint '{checkpoint.Id}' assertion on '{assertion.Path}' uses false; write the opposite operator instead.");
            }
        }

        var stepIds = new HashSet<string>(StringComparer.Ordinal);
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        var previousClock = scenario.Clock!.Start;
        foreach (var step in scenario.Steps!)
        {
            if (string.IsNullOrWhiteSpace(step.Id) || !stepIds.Add(step.Id))
                Fail($"step id '{step.Id}' is blank or duplicated.");
            if (!RehearsalStepKinds.All.Contains(step.Kind ?? string.Empty))
                Fail($"step '{step.Id}' has unknown kind '{step.Kind}'.");

            if (step.Kind == RehearsalStepKinds.Http)
            {
                if (step.Request is null || string.IsNullOrWhiteSpace(step.Request.Method) || string.IsNullOrWhiteSpace(step.Request.Route))
                    Fail($"step '{step.Id}' needs a request with a method and a route.");
                if (!step.Request!.Route.StartsWith("/api/", StringComparison.Ordinal))
                    Fail($"step '{step.Id}' route must start with '/api/'.");
                if (step.Request.Body is not null && step.Request.BodyFile is not null)
                    Fail($"step '{step.Id}' sets both body and bodyFile.");
                if (step.Request.BodyFile is { } bodyFile)
                {
                    var full = Path.GetFullPath(Path.Combine(scenario.SourceDirectory, bodyFile));
                    if (!full.StartsWith(Path.GetFullPath(scenario.SourceDirectory) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                        Fail($"step '{step.Id}' bodyFile '{bodyFile}' leaves the scenario directory.");
                    if (!File.Exists(full))
                        Fail($"step '{step.Id}' bodyFile '{bodyFile}' does not exist.");
                }

                if (step.Actor is null || !scenario.Actors.ContainsKey(step.Actor))
                    Fail($"step '{step.Id}' names actor '{step.Actor}', which the scenario does not declare.");
            }
            else if (step.Kind == RehearsalStepKinds.Service)
            {
                if (string.IsNullOrWhiteSpace(step.Operation))
                    Fail($"step '{step.Id}' is a service step and needs an operation.");
                if (step.Request is not null)
                    Fail($"step '{step.Id}' is a service step and cannot carry a request.");
            }
            else
            {
                if (step.To is not { } to)
                    Fail($"step '{step.Id}' needs a 'to' timestamp.");
                else if (to < previousClock)
                    Fail($"step '{step.Id}' moves the clock backwards.");
                else
                    previousClock = to;
                if (step.Checkpoints is { Count: > 0 })
                    Fail($"step '{step.Id}' is a clock step and cannot carry checkpoints.");
            }

            if (step.Retains is { } retains && (string.IsNullOrWhiteSpace(retains.ArtifactId) || string.IsNullOrWhiteSpace(retains.ContentHashSha256)))
                Fail($"step '{step.Id}' retains an artifact without an id or a content hash.");

            foreach (var checkpointId in step.Checkpoints ?? [])
            {
                if (!checkpointIds.Contains(checkpointId))
                    Fail($"step '{step.Id}' references unknown checkpoint '{checkpointId}'.");
                if (!referenced.Add(checkpointId))
                    Fail($"checkpoint '{checkpointId}' is evaluated by more than one step.");
            }
        }

        var unused = checkpointIds.Except(referenced).ToArray();
        if (unused.Length > 0)
            Fail($"checkpoints never evaluated by a step: {string.Join(", ", unused)}.");
    }
}

public static class RepositoryRoot
{
    public static string Find()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new InvalidOperationException($"Could not locate the repository root (Meridian.sln) from '{AppContext.BaseDirectory}'.");
    }
}
