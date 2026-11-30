using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>The governed input group a strategy-version change belongs to.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StrategyVersionChangeCategory>))]
public enum StrategyVersionChangeCategory
{
    Parameters,
    Universe,
    DecisionRules,
    CostAssumptions,
    RiskLimits,
    DataDependency
}

/// <summary>Section and change state tokens shared by the browser and WPF clients.</summary>
public static class StrategyVersionDiffTokens
{
    public const string Changed = "changed";
    public const string Unchanged = "unchanged";
    public const string NotRecorded = "not-recorded";
    public const string Added = "added";
    public const string Removed = "removed";

    public const string StatusCompared = "compared";
    public const string StatusUnversioned = "unversioned";
    public const string StatusNoComparison = "no-comparison";
}

/// <summary>One governed input that differs between two retained strategy versions.</summary>
public sealed record StrategyVersionChange(
    StrategyVersionChangeCategory Category,
    string Subject,
    string ChangeKind,
    string? BaseValue,
    string? TargetValue);

/// <summary>All changes in one governed input group, or an explicit unchanged / not-recorded state.</summary>
public sealed record StrategyVersionDiffSection(
    StrategyVersionChangeCategory Category,
    string State,
    IReadOnlyList<StrategyVersionChange> Changes,
    string? Note = null);

/// <summary>
/// Read-only comparison of the strategy version a run was approved against and another version.
/// It explains an approval reset; it never grants, extends, or restores approval.
/// </summary>
public sealed record StrategyVersionDiffDto(
    string RunId,
    string Status,
    string? BaseArtifactId,
    string BaseLabel,
    string? TargetArtifactId,
    string TargetLabel,
    string? Route,
    bool IsIdentical,
    bool ApprovalReusable,
    string Summary,
    IReadOnlyList<StrategyVersionDiffSection> Sections);
