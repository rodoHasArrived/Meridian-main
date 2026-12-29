namespace Meridian.Contracts.Workstation;

/// <summary>Evidence kinds and standings used by the strategy revision assessment.</summary>
public static class StrategyRevisionAssessmentTokens
{
    public const string KindBacktest = "backtest";
    public const string KindWalkForward = "walk-forward";
    public const string KindPaperApproval = "paper-approval";
    public const string KindPaperRun = "paper-run";
    /// <summary>A retained review of a paper or live run beside its research.</summary>
    public const string KindRunReview = "run-review";
    public const string KindLiveApproval = "live-approval";
    public const string KindLiveAuthorization = "live-authorization";

    /// <summary>Both sides are one version, so the retained records belong to both.</summary>
    public const string SameVersion = "same-version";

    /// <summary>
    /// The governed inputs are the same, but the saved design was saved again after the run. The
    /// records name the earlier saved revision, and the promotion review asks for a new backtest.
    /// </summary>
    public const string SameInputsResaved = "same-inputs-resaved";

    /// <summary>Retained for the base version and not for the other one.</summary>
    public const string ToProduceAgain = "to-produce-again";

    /// <summary>Each version retains its own records of this kind.</summary>
    public const string HeldByBoth = "held-by-both";

    /// <summary>Retained for the other version only.</summary>
    public const string HeldByTargetOnly = "held-by-target-only";

    /// <summary>Neither version retains a record of this kind.</summary>
    public const string NotHeld = "not-held";

    /// <summary>The source that holds this kind could not be read. Unknown is not "none".</summary>
    public const string Unavailable = "unavailable";
}

/// <summary>One retained record that belongs to a strategy version.</summary>
/// <param name="RunId">The run the record is retained on, or the run an approval was decided for.</param>
/// <param name="PromotionId">The approval record, for approval and authorization kinds.</param>
/// <param name="RecordedAt">When the record was retained.</param>
/// <param name="Detail">What the record is, in words.</param>
/// <param name="State">Current state of a live authorization; null for other kinds.</param>
public sealed record StrategyRevisionEvidenceItemDto(
    string RunId,
    string? PromotionId,
    DateTimeOffset RecordedAt,
    string Detail,
    string? State = null);

/// <summary>What each of the two versions retains of one kind of evidence or approval.</summary>
/// <param name="BaseCount">Records retained for the base version; null when the source could not be read.</param>
/// <param name="TargetCount">Records retained for the other version; null when the source could not be read.</param>
/// <param name="Base">The most recent base-version records, newest first.</param>
/// <param name="Target">The most recent records of the other version, newest first.</param>
public sealed record StrategyRevisionEvidenceLineDto(
    string Kind,
    string Label,
    string Standing,
    int? BaseCount,
    int? TargetCount,
    IReadOnlyList<StrategyRevisionEvidenceItemDto> Base,
    IReadOnlyList<StrategyRevisionEvidenceItemDto> Target,
    string Detail);

/// <summary>
/// Read-only statement of which retained evidence and approvals belong to the strategy version a
/// run used, and which of them another version does not have. It grants, extends and withdraws
/// nothing; the promotion service decides what a version needs.
/// </summary>
/// <param name="Status">A <see cref="StrategyVersionDiffTokens"/> status; lines are present only when compared.</param>
/// <param name="ChangedInputs">Governed input groups that differ between the versions.</param>
/// <param name="UnattributedRunCount">Runs of the strategy that retained no version and so belong to neither side; null when not compared.</param>
/// <param name="OtherVersionRunCount">Runs of the strategy retained under a third version; null when not compared.</param>
/// <param name="UnassignedApprovalCount">
/// Approvals recorded for the strategy that could not be assigned to a version within the caller's
/// scope: the source run is gone, carries no tenant and company, or retained no version. Null when
/// the approval history was not read.
/// </param>
public sealed record StrategyRevisionAssessmentDto(
    string RunId,
    string Status,
    string? BaseArtifactId,
    string BaseLabel,
    string? TargetArtifactId,
    string TargetLabel,
    bool IsIdentical,
    bool ApprovalReusable,
    string Summary,
    IReadOnlyList<string> ChangedInputs,
    IReadOnlyList<StrategyRevisionEvidenceLineDto> Evidence,
    int? UnattributedRunCount,
    int? OtherVersionRunCount,
    int? UnassignedApprovalCount,
    IReadOnlyList<string> Notes,
    string AuthorityStatement);
