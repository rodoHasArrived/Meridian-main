using System.Text.Json;

namespace Meridian.Rehearsal.Tests.Scenarios;

/// <summary>
/// One declarative acceptance rehearsal: ordered steps against the shared routes and named
/// checkpoints that say which roadmap exit criteria each assertion supports.
/// </summary>
public sealed record RehearsalScenario(
    string Id,
    string Title,
    string EvidenceLabel,
    RehearsalClock Clock,
    RehearsalPeriod Period,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Actors,
    IReadOnlyList<RehearsalStep> Steps,
    IReadOnlyList<RehearsalCheckpoint> Checkpoints)
{
    /// <summary>Raw fixture text, kept so the evidence bundle retains exactly what ran.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string SourceText { get; init; } = string.Empty;

    /// <summary>Directory holding the scenario file; body files resolve against it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string SourceDirectory { get; init; } = string.Empty;
}

public sealed record RehearsalClock(DateTimeOffset Start);

public sealed record RehearsalPeriod(DateOnly From, DateOnly To);

public sealed record RehearsalStep(
    string Id,
    string Kind,
    string? Actor = null,
    RehearsalRequest? Request = null,
    int? ExpectStatus = null,
    IReadOnlyDictionary<string, string>? Capture = null,
    IReadOnlyList<string>? Checkpoints = null,
    DateTimeOffset? To = null);

/// <summary>An HTTP request. <see cref="Body"/> and <see cref="BodyFile"/> are mutually exclusive.</summary>
public sealed record RehearsalRequest(
    string Method,
    string Route,
    string? BodyFile = null,
    JsonElement? Body = null);

public sealed record RehearsalCheckpoint(
    string Id,
    IReadOnlyList<RehearsalCoverage> Covers,
    IReadOnlyList<RehearsalAssertion> Assert);

/// <summary>A roadmap item and the 1-based indexes of the exit criteria a checkpoint supports.</summary>
public sealed record RehearsalCoverage(string Item, IReadOnlyList<int> Criteria);

/// <summary>Exactly one of <see cref="EqualTo"/>, <see cref="Count"/>, <see cref="Exists"/> or <see cref="Absent"/> is set.</summary>
public sealed record RehearsalAssertion(
    string Path,
    [property: System.Text.Json.Serialization.JsonPropertyName("equals")] string? EqualTo = null,
    int? Count = null,
    bool? Exists = null,
    bool? Absent = null);

public static class RehearsalStepKinds
{
    public const string Http = "http";
    public const string AdvanceClock = "advance-clock";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { Http, AdvanceClock };
}
