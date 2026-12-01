using Meridian.Rehearsal.Tests.Scenarios;

namespace Meridian.Rehearsal.Tests.Runner;

public enum RehearsalOutcome
{
    Passed,
    Failed,
    NotReached,
}

public sealed record RehearsalStepResult(
    string StepId,
    string Kind,
    RehearsalOutcome Outcome,
    string? Actor = null,
    string? Method = null,
    string? Route = null,
    int? HttpStatus = null,
    string? RequestBody = null,
    string? ResponseBody = null,
    string? Failure = null);

/// <summary>What one assertion saw. <see cref="Actual"/> is what makes two runs comparable.</summary>
public sealed record RehearsalAssertionResult(string Path, string Expectation, string? Actual, bool Passed);

public sealed record RehearsalCheckpointResult(
    string CheckpointId,
    string? StepId,
    RehearsalOutcome Outcome,
    IReadOnlyList<RehearsalCoverage> Covers,
    IReadOnlyList<RehearsalAssertionResult> Assertions)
{
    public IEnumerable<string> Failures
        => Assertions.Where(static a => !a.Passed).Select(a => $"{CheckpointId}: {a.Path} expected {a.Expectation}, saw {a.Actual ?? "<nothing>"}");
}

public sealed record RehearsalRunResult(
    RehearsalScenario Scenario,
    IReadOnlyList<RehearsalStepResult> Steps,
    IReadOnlyList<RehearsalCheckpointResult> Checkpoints,
    IReadOnlyList<RehearsalRetainedArtifact> RetainedArtifacts)
{
    public bool Passed
        => Steps.All(static s => s.Outcome == RehearsalOutcome.Passed) && Checkpoints.All(static c => c.Outcome == RehearsalOutcome.Passed);

    public IReadOnlyList<string> Failures
        => [.. Steps.Where(static s => s.Outcome == RehearsalOutcome.Failed).Select(static s => $"step {s.StepId}: {s.Failure}"),
            .. Checkpoints.SelectMany(static c => c.Failures),
            .. Checkpoints.Where(static c => c.Outcome == RehearsalOutcome.NotReached).Select(static c => $"{c.CheckpointId}: not reached")];
}
