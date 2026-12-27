using System.Text.Json.Serialization;

namespace Meridian.Contracts.Ledger;

/// <summary>How one rule id differs between a baseline and a candidate accounting-policy version.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AccountingPolicyRuleChangeKindDto>))]
public enum AccountingPolicyRuleChangeKindDto
{
    Unchanged = 0,
    Added = 1,
    Removed = 2,
    Modified = 3
}

/// <summary>
/// Whether a rule change loosens or tightens the controls posting relies on (approval, evidence and
/// automatic-posting authority). <see cref="Relaxed"/> always requires governance review.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AccountingPolicyGovernanceEffectDto>))]
public enum AccountingPolicyGovernanceEffectDto
{
    None = 0,
    Tightened = 1,
    Relaxed = 2,

    /// <summary>One control was relaxed and another tightened; treated as relaxed for review.</summary>
    Mixed = 3
}

/// <summary>How the rule a source event would route to changes between the two versions.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AccountingPolicyRoutingChangeDto>))]
public enum AccountingPolicyRoutingChangeDto
{
    /// <summary>The same rule id with the same definition is selected under both versions.</summary>
    Unchanged = 0,

    /// <summary>The same rule id is selected, but its definition differs.</summary>
    RuleRevised = 1,

    /// <summary>A different rule id is selected.</summary>
    Rerouted = 2,

    /// <summary>The baseline selects a rule; the candidate selects nothing (no match, ambiguous or conflicting).</summary>
    NewlyUnresolved = 3,

    /// <summary>The baseline selects nothing; the candidate selects a rule.</summary>
    NewlyResolved = 4,

    /// <summary>Neither version selects a rule.</summary>
    StillUnresolved = 5
}

[JsonConverter(typeof(JsonStringEnumConverter<AccountingPolicyComparisonSeverityDto>))]
public enum AccountingPolicyComparisonSeverityDto
{
    Info = 0,

    /// <summary>A change a reviewer must examine before the candidate is used for posting.</summary>
    Warning = 1,

    /// <summary>The candidate, as configured, would refuse or cannot deterministically route a source event.</summary>
    Critical = 2
}

/// <summary>Identity and applicability of one side of a comparison.</summary>
public sealed record AccountingPolicyVersionReferenceDto(
    string PolicyId,
    string Version,
    AccountingBasisKindDto AccountingBasis,
    DateOnly EffectiveFrom,
    DateOnly? EffectiveTo,
    bool IsDefault,
    string? RulePackId,
    string? RulePackVersion,
    int RuleCount,
    string? FundProfileId = null,
    Guid? FundStructureNodeId = null,
    string? InstrumentId = null,
    Guid? SourceEventId = null);

/// <summary>One field whose value differs between the baseline and the candidate. Values are invariant text.</summary>
public sealed record AccountingPolicyFieldChangeDto(string Field, string? Baseline, string? Candidate);

/// <summary>The comparison of one rule id across the two rule packs.</summary>
public sealed record AccountingPolicyRuleComparisonDto(
    string RuleId,
    AccountingPolicyRuleChangeKindDto Change,
    AccountingPolicyRuleDto? Baseline,
    AccountingPolicyRuleDto? Candidate,
    IReadOnlyList<AccountingPolicyFieldChangeDto> FieldChanges,
    AccountingPolicyGovernanceEffectDto GovernanceEffect,
    IReadOnlyList<string> GovernanceChanges);

/// <summary>
/// The rule a source event type would be routed to under each version, computed by the same selector
/// posting uses, and whether each version grants automatic posting for that source event type.
/// </summary>
public sealed record AccountingPolicyRoutingImpactDto(
    string SourceEventType,
    AccountingPolicyRuleSelectionDto Baseline,
    AccountingPolicyRuleSelectionDto Candidate,
    AccountingPolicyRoutingChangeDto Change,
    bool BaselineAuthorizesAutomaticPosting,
    bool CandidateAuthorizesAutomaticPosting,
    string Explanation);

/// <summary>A reviewer-facing finding with a stable code.</summary>
public sealed record AccountingPolicyComparisonFindingDto(
    string Code,
    AccountingPolicyComparisonSeverityDto Severity,
    string Message,
    string? RuleId = null,
    string? SourceEventType = null);

/// <summary>
/// Read-only comparison of two retained accounting-policy versions: policy applicability changes,
/// rule-pack changes, governance-control changes, per-source-event routing impact and findings.
/// </summary>
/// <remarks>
/// Producing a comparison activates nothing, selects nothing for posting and confers no posting
/// authority. Retained journals keep the policy and rule versions they were posted under; a candidate
/// version never applies retroactively.
/// </remarks>
public sealed record AccountingPolicyComparisonDto(
    AccountingPolicyVersionReferenceDto Baseline,
    AccountingPolicyVersionReferenceDto Candidate,
    IReadOnlyList<AccountingPolicyFieldChangeDto> PolicyChanges,
    IReadOnlyList<AccountingPolicyRuleComparisonDto> Rules,
    IReadOnlyList<AccountingPolicyRoutingImpactDto> Routing,
    IReadOnlyList<AccountingPolicyComparisonFindingDto> Findings,
    string Statement)
{
    /// <summary>True when any rule or policy field changed or any finding is above <see cref="AccountingPolicyComparisonSeverityDto.Info"/>.</summary>
    public bool RequiresGovernanceReview
        => PolicyChanges.Count > 0
           || Rules.Any(static rule => rule.Change != AccountingPolicyRuleChangeKindDto.Unchanged)
           || Findings.Any(static finding => finding.Severity != AccountingPolicyComparisonSeverityDto.Info);

    /// <summary>True when the candidate cannot deterministically route at least one compared source event.</summary>
    public bool HasCriticalFindings
        => Findings.Any(static finding => finding.Severity == AccountingPolicyComparisonSeverityDto.Critical);
}
