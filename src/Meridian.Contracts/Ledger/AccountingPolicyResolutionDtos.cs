namespace Meridian.Contracts.Ledger;

/// <summary>How an accounting-policy query resolved.</summary>
public enum AccountingPolicyResolutionOutcomeDto
{
    /// <summary>Exactly one policy ranked first under the documented precedence.</summary>
    Selected = 0,

    /// <summary>No retained policy applies to the query's basis, date and scope.</summary>
    NoMatch = 1,

    /// <summary>
    /// Two or more applicable policies share the top rank (scope specificity, default flag and
    /// effective-from date). Nothing is selected: the configuration must be corrected or the query
    /// must pin a policy id and version.
    /// </summary>
    Ambiguous = 2
}

/// <summary>Where one retained policy landed in a resolution.</summary>
public enum AccountingPolicyCandidateStatusDto
{
    Selected = 0,
    Tied = 1,
    OutRanked = 2,
    Excluded = 3
}

/// <summary>One retained policy considered by a resolution, with the reasons it was or was not chosen.</summary>
public sealed record AccountingPolicyResolutionCandidateDto(
    string PolicyId,
    string Version,
    AccountingBasisKindDto AccountingBasis,
    string DisplayName,
    DateOnly EffectiveFrom,
    DateOnly? EffectiveTo,
    bool IsDefault,
    int ScopeSpecificity,
    AccountingPolicyCandidateStatusDto Status,
    IReadOnlyList<string> Reasons,
    string? FundProfileId = null,
    Guid? FundStructureNodeId = null,
    string? InstrumentId = null,
    Guid? SourceEventId = null);

/// <summary>
/// A read-only decision trace for one accounting-policy query. Produced by the same evaluation the
/// posting services use, so the explanation cannot drift from the selection it explains.
/// </summary>
public sealed record AccountingPolicyResolutionExplanationDto(
    AccountingPolicyQuery Query,
    DateOnly EffectiveDate,
    bool EffectiveDateFromClock,
    AccountingPolicyResolutionOutcomeDto Outcome,
    string? SelectedPolicyId,
    string? SelectedVersion,
    IReadOnlyList<AccountingPolicyResolutionCandidateDto> Candidates,
    IReadOnlyList<string> PrecedenceOrder,
    string Summary);

/// <summary>How a rule in a policy's rule pack was (or was not) selected.</summary>
public enum AccountingPolicyRuleSelectionOutcomeDto
{
    Selected = 0,

    /// <summary>No rule in the pack applies, or a requested rule id does not exist in the pack.</summary>
    NoMatch = 1,

    /// <summary>Several rules apply equally; selection by pack order is refused.</summary>
    Ambiguous = 2,

    /// <summary>The explicitly requested rule exists but contradicts the requested treatment or source event type.</summary>
    Conflicting = 3
}

/// <summary>Which criterion selected the rule.</summary>
public enum AccountingPolicyRuleSelectionBasisDto
{
    None = 0,
    ExplicitRuleId = 1,
    TreatmentAndSourceEvent = 2,
    TreatmentKind = 3,
    SourceEventType = 4,

    /// <summary>
    /// The pack holds exactly one rule and no criterion matched a rule. The single rule is the
    /// policy's catch-all governed treatment (for example the seeded approval-gated default). This is
    /// reported so lineage never presents a default as a specific match.
    /// </summary>
    SinglePackDefault = 5
}

/// <summary>Criteria for choosing one rule inside a resolved policy's rule pack.</summary>
/// <param name="RuleIdFromValidatedRulePackReference">
/// True when <paramref name="RuleId"/> comes from a typed rule-pack reference whose membership the
/// caller already validated against the authoritative pack (the Rules Studio selection). The rule must
/// still exist and is never substituted, but its treatment and source-event metadata are not required
/// to agree with the event, because that reference binds by rule id.
/// </param>
public sealed record AccountingPolicyRuleSelectionRequestDto(
    string? RuleId = null,
    AccountingTreatmentKindDto? TreatmentKind = null,
    string? SourceEventType = null,
    bool RuleIdFromValidatedRulePackReference = false);

/// <summary>The outcome of selecting a rule from a policy's rule pack.</summary>
public sealed record AccountingPolicyRuleSelectionDto(
    string PolicyId,
    string PolicyVersion,
    string? RulePackId,
    string? RulePackVersion,
    AccountingPolicyRuleSelectionRequestDto Request,
    AccountingPolicyRuleSelectionOutcomeDto Outcome,
    AccountingPolicyRuleSelectionBasisDto Basis,
    AccountingPolicyRuleDto? Rule,
    IReadOnlyList<string> CandidateRuleIds,
    string Reason)
{
    public bool IsSelected => Outcome == AccountingPolicyRuleSelectionOutcomeDto.Selected && Rule is not null;
}

/// <summary>
/// Read-only explanation of which accounting policy, and optionally which rule of its pack, a
/// posting service would use for the given scope. Inspecting it confers no posting authority.
/// </summary>
public sealed record AccountingPolicySelectionReportDto(
    AccountingPolicyResolutionExplanationDto Resolution,
    AccountingPolicyRuleSelectionDto? RuleSelection);
