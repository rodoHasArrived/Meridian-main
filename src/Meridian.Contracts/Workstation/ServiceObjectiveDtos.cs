namespace Meridian.Contracts.Workstation;

/// <summary>State tokens carried by <see cref="ServiceObjectiveDto"/>.</summary>
public static class ServiceObjectiveStates
{
    public const string Healthy = "healthy";
    public const string Warning = "warning";
    public const string Violation = "violation";

    /// <summary>There is nothing to measure right now. Never reported as healthy.</summary>
    public const string NotMeasured = "not-measured";
}

/// <summary>The service objectives this process evaluates, and when it last did so.</summary>
/// <param name="EvaluatedAt">Time of the last evaluation, or null before the first one.</param>
/// <param name="Objectives">Every registered objective, measured or not.</param>
public sealed record ServiceObjectiveBoardDto(
    DateTimeOffset? EvaluatedAt,
    IReadOnlyList<ServiceObjectiveDto> Objectives);

/// <summary>One service objective with its latest reading.</summary>
/// <param name="Id">Objective id, for example SLO-ING-001.</param>
/// <param name="Name">Readable name.</param>
/// <param name="Description">What the objective measures.</param>
/// <param name="State">One of <see cref="ServiceObjectiveStates"/>.</param>
/// <param name="Value">Latest reading, or null when not measured.</param>
/// <param name="TargetValue">Value the objective commits to.</param>
/// <param name="CriticalThreshold">Value at which the objective is violated.</param>
/// <param name="Unit">Unit of the three figures.</param>
/// <param name="Reason">Why there is no reading; null when there is one.</param>
/// <param name="ViolatedSince">When the current violation began, or null when there is none.</param>
/// <param name="AlertRaised">True once the violation has lasted long enough to raise an alert.</param>
/// <param name="AlertAfterSeconds">How long a violation must last before it raises an alert.</param>
/// <param name="RunbookSection">Repository path of the operator runbook section.</param>
/// <param name="ImmediateActions">First steps from the runbook registry.</param>
public sealed record ServiceObjectiveDto(
    string Id,
    string Name,
    string Description,
    string State,
    double? Value,
    double TargetValue,
    double CriticalThreshold,
    string Unit,
    string? Reason,
    DateTimeOffset? ViolatedSince,
    bool AlertRaised,
    int AlertAfterSeconds,
    string RunbookSection,
    IReadOnlyList<string> ImmediateActions);

/// <summary>One monitoring alert, newest first in the list the health-events route returns.</summary>
/// <param name="Id">Alert id. Stable, so a client can de-duplicate repeated polls.</param>
/// <param name="EventType">Alert category.</param>
/// <param name="Severity">Info, Warning, Error or Critical.</param>
/// <param name="Source">Component that raised the alert.</param>
/// <param name="Title">Short summary.</param>
/// <param name="Message">What happened and what to do first.</param>
/// <param name="Timestamp">When the alert was raised.</param>
/// <param name="Details">Objective id, runbook section and other named values.</param>
public sealed record SystemEventDto(
    string Id,
    string EventType,
    string Severity,
    string Source,
    string Title,
    string Message,
    DateTimeOffset Timestamp,
    IReadOnlyDictionary<string, string>? Details);
