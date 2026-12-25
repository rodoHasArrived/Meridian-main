using Meridian.Backtesting.Sdk;
using Meridian.Strategies.Models;

namespace Meridian.Strategies.Promotions;

/// <summary>
/// Builds the durable <see cref="StrategyPromotionRecord"/> for a promotion decision.
/// Eligibility is decided by <c>PromotionService</c> through the F# promotion policy
/// (<c>PromotionInterop.EvaluatePromotionPolicy</c>); this type evaluates nothing.
/// </summary>
public sealed class BacktestToLivePromoter
{
    /// <summary>
    /// Creates a promotion record that pins the strategy version, parameters, and
    /// qualifying metrics for audit trail purposes.
    /// </summary>
    public StrategyPromotionRecord CreatePromotionRecord(
        BacktestResult result,
        string strategyId,
        string strategyName,
        RunType sourceRunType,
        RunType targetRunType,
        string sourceRunId,
        string? targetRunId,
        string decision,
        string? approvedBy = null,
        string? approvalReason = null,
        string? reviewNotes = null,
        string[]? approvalChecklist = null,
        string[]? evidenceReferences = null,
        string? manualOverrideId = null,
        string? auditReference = null,
        string? promotionId = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        return new StrategyPromotionRecord(
            PromotionId: promotionId ?? Guid.NewGuid().ToString("N"),
            StrategyId: strategyId,
            StrategyName: strategyName,
            SourceRunType: sourceRunType,
            TargetRunType: targetRunType,
            SourceRunId: sourceRunId,
            TargetRunId: targetRunId,
            QualifyingSharpe: result.Metrics.SharpeRatio,
            QualifyingMaxDrawdownPercent: result.Metrics.MaxDrawdownPercent,
            QualifyingTotalReturn: result.Metrics.TotalReturn,
            Decision: decision,
            PromotedAt: DateTimeOffset.UtcNow,
            ApprovalReason: approvalReason,
            ReviewNotes: reviewNotes,
            ApprovalChecklist: approvalChecklist is { Length: > 0 } ? [.. approvalChecklist] : null,
            EvidenceReferences: evidenceReferences is { Length: > 0 } ? [.. evidenceReferences] : null,
            AuditReference: auditReference,
            ApprovedBy: approvedBy,
            ManualOverrideId: manualOverrideId);
    }
}

/// <summary>
/// Stable decision labels persisted into durable promotion history.
/// </summary>
public static class PromotionDecisionKinds
{
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
}

/// <summary>Minimum thresholds that a strategy must meet to be eligible for promotion.</summary>
/// <param name="MinSharpeRatio">Minimum full-period backtest Sharpe ratio.</param>
/// <param name="MaxAllowedDrawdownPercent">Maximum tolerated full-period drawdown.</param>
/// <param name="MinTotalReturn">Minimum full-period total return.</param>
/// <param name="MinOutOfSampleSharpe">Minimum stitched out-of-sample Sharpe when walk-forward
/// evidence is recorded for the run.</param>
/// <param name="MinWalkForwardDegradationRatio">Minimum out-of-sample / in-sample objective
/// ratio; values below this floor indicate the in-sample edge did not survive out of sample.</param>
/// <param name="RequireWalkForwardEvidenceForLive">When true, paper runs cannot be promoted to
/// live on a single full-period backtest alone — recorded walk-forward evidence is required.</param>
/// <param name="MaxOutOfSampleDrawdownPercent">Maximum tolerated drawdown of the stitched
/// out-of-sample equity curve when walk-forward evidence is recorded.</param>
public sealed record PromotionCriteria(
    double MinSharpeRatio,
    decimal MaxAllowedDrawdownPercent,
    decimal MinTotalReturn,
    double MinOutOfSampleSharpe = 0.0,
    double MinWalkForwardDegradationRatio = 0.5,
    bool RequireWalkForwardEvidenceForLive = true,
    decimal MaxOutOfSampleDrawdownPercent = 0.25m)
{
    /// <summary>Default floor for <see cref="MinDeflatedSharpeProbability"/>.</summary>
    public const double DefaultMinDeflatedSharpeProbability = 0.5;

    /// <summary>
    /// Minimum deflated Sharpe probability (0 to 1) when the run was selected from more than one
    /// recorded variant: the chance that its true Sharpe ratio beats what the best of that many
    /// no-skill variants would be expected to show (backtesting-008). The default, 0.5, refuses a
    /// selected run that is more likely luck than skill. It applies only when the probability
    /// could be computed; a single variant is judged on its raw Sharpe ratio as before. Null
    /// leaves selection as a disclosure only.
    /// </summary>
    public double? MinDeflatedSharpeProbability { get; init; } = DefaultMinDeflatedSharpeProbability;

    /// <summary>Conservative default criteria suitable for first-time promotion to paper trading.</summary>
    public static readonly PromotionCriteria Default = new(
        MinSharpeRatio: 0.5,
        MaxAllowedDrawdownPercent: 0.25m,
        MinTotalReturn: 0.0m);
}

/// <summary>
/// An immutable audit record generated when a strategy is promoted to a higher-risk run type.
/// Should be serialised and stored alongside the strategy's run history.
/// </summary>
public sealed record StrategyPromotionRecord(
    string PromotionId,
    string StrategyId,
    string StrategyName,
    RunType SourceRunType,
    RunType TargetRunType,
    string SourceRunId,
    string? TargetRunId,
    double QualifyingSharpe,
    decimal QualifyingMaxDrawdownPercent,
    decimal QualifyingTotalReturn,
    string Decision,
    DateTimeOffset PromotedAt,
    string? ApprovalReason = null,
    string? ReviewNotes = null,
    string[]? ApprovalChecklist = null,
    string[]? EvidenceReferences = null,
    string? AuditReference = null,
    string? ApprovedBy = null,
    string? ManualOverrideId = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? StrategyVersionSha256 { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceInputHashSha256 { get; init; }

    public string? StrategyArtifactId { get; init; }
    public StrategyLiveAuthorization? LiveAuthorization { get; init; }

    /// <summary>The budget approved for the target run; null when none was set.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Meridian.Execution.Sdk.StrategyRunBudget? RunBudget { get; init; }
    public StrategyLiveAuthorizationStatus? LiveAuthorizationStatus { get; init; }

    /// <summary>What the reviewer confirmed item by item; null when the approval gave only the checklist.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Services.PromotionChecklistReview[]? ChecklistReviews { get; init; }

    /// <summary>What the evaluation disclosed when the run was approved; null on earlier records.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Services.PromotionDisclosure[]? Disclosures { get; init; }

    /// <summary>Ids of <see cref="Disclosures"/> the approver acknowledged; null when none was asked for.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? AcknowledgedDisclosures { get; init; }

    /// <summary>
    /// How the strategy behaved in the research it was promoted on, recorded at approval so the
    /// promoted run can be read against it. Null on earlier records and when no retained result
    /// could be read. Descriptive only: no gate reads it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExpectedBehaviourEnvelope? ExpectedBehaviour { get; init; }
}
