using System.Globalization;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Text;

namespace Meridian.FinancialOperations.Ledger;

/// <summary>
/// Compares two retained accounting-policy versions before a reviewer relies on the candidate:
/// applicability (basis, scope, effective window), rule-pack differences, changes to the approval,
/// evidence and automatic-posting controls, and how each source event type would be routed.
/// </summary>
/// <remarks>
/// <para>Routing is computed with <see cref="AccountingPolicyRuleSelector"/>, the selector posting
/// uses, so the comparison cannot disagree with what posting would do. Automatic-posting authority is
/// checked with <see cref="AccountingPolicyRuleSelector.RequireAutomaticPostingRule"/>.</para>
/// <para>The comparison is pure and read-only. It activates nothing and never re-evaluates retained
/// journals: a posted journal keeps the policy and rule versions it recorded.</para>
/// </remarks>
public static class AccountingPolicyVersionComparer
{
    public const string Statement =
        "Read-only comparison. Neither version is activated or selected for posting by this report, and retained journals keep the policy and rule versions they were posted under.";

    public static AccountingPolicyComparisonDto Compare(
        AccountingPolicyDto baseline,
        AccountingPolicyDto candidate,
        IEnumerable<string>? additionalSourceEventTypes = null)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);

        var findings = new List<AccountingPolicyComparisonFindingDto>();
        var policyChanges = ComparePolicyFields(baseline, candidate);
        AddApplicabilityFindings(baseline, candidate, findings);

        var rules = CompareRules(baseline, candidate);
        foreach (var rule in rules)
            AddRuleFindings(rule, findings);
        AddDuplicateApplicabilityFindings(candidate, findings);

        var routing = SourceEventTypes(baseline, candidate, additionalSourceEventTypes)
            .Select(sourceEventType => Route(baseline, candidate, sourceEventType))
            .ToArray();
        foreach (var impact in routing)
            AddRoutingFindings(impact, findings);

        return new AccountingPolicyComparisonDto(
            Reference(baseline),
            Reference(candidate),
            policyChanges,
            rules,
            routing,
            findings
                .OrderByDescending(static finding => finding.Severity)
                .ThenBy(static finding => finding.Code, StringComparer.Ordinal)
                .ThenBy(static finding => finding.RuleId ?? finding.SourceEventType, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            Statement);
    }

    // ------------------------------------------------------------------ policy level

    private static IReadOnlyList<AccountingPolicyFieldChangeDto> ComparePolicyFields(AccountingPolicyDto baseline, AccountingPolicyDto candidate)
    {
        var changes = new List<AccountingPolicyFieldChangeDto>();
        Field(changes, nameof(AccountingPolicyDto.AccountingBasis), baseline.AccountingBasis.ToString(), candidate.AccountingBasis.ToString());
        Field(changes, nameof(AccountingPolicyDto.EffectiveFrom), Date(baseline.EffectiveFrom), Date(candidate.EffectiveFrom));
        Field(changes, nameof(AccountingPolicyDto.EffectiveTo), Date(baseline.EffectiveTo), Date(candidate.EffectiveTo));
        Field(changes, nameof(AccountingPolicyDto.IsDefault), Bool(baseline.IsDefault), Bool(candidate.IsDefault));
        Field(changes, nameof(AccountingPolicyDto.FundProfileId), TextPrimitives.NormalizeOptional(baseline.FundProfileId), TextPrimitives.NormalizeOptional(candidate.FundProfileId), ignoreCase: true);
        Field(changes, nameof(AccountingPolicyDto.FundStructureNodeId), baseline.FundStructureNodeId?.ToString("D"), candidate.FundStructureNodeId?.ToString("D"));
        Field(changes, nameof(AccountingPolicyDto.InstrumentId), TextPrimitives.NormalizeOptional(baseline.InstrumentId), TextPrimitives.NormalizeOptional(candidate.InstrumentId), ignoreCase: true);
        Field(changes, nameof(AccountingPolicyDto.SourceEventId), baseline.SourceEventId?.ToString("D"), candidate.SourceEventId?.ToString("D"));
        Field(changes, nameof(AccountingPolicyRulePackDto.RulePackId), baseline.RulePack?.RulePackId, candidate.RulePack?.RulePackId);
        Field(changes, nameof(AccountingPolicyRulePackDto.RulePackVersion), baseline.RulePack?.RulePackVersion, candidate.RulePack?.RulePackVersion);
        Field(changes, nameof(AccountingPolicyDto.RulesJson), TextPrimitives.NormalizeOptional(baseline.RulesJson), TextPrimitives.NormalizeOptional(candidate.RulesJson));
        return changes;
    }

    private static void AddApplicabilityFindings(
        AccountingPolicyDto baseline,
        AccountingPolicyDto candidate,
        List<AccountingPolicyComparisonFindingDto> findings)
    {
        if (baseline.AccountingBasis != candidate.AccountingBasis)
        {
            findings.Add(new("accounting-basis-differs", AccountingPolicyComparisonSeverityDto.Info,
                $"The versions apply to different accounting bases ({baseline.AccountingBasis} and {candidate.AccountingBasis}). This is a basis comparison, not a revision: both can be in force at once."));
            return;
        }

        var samePolicy = string.Equals(baseline.PolicyId, candidate.PolicyId, StringComparison.OrdinalIgnoreCase);
        if (samePolicy && string.Equals(baseline.Version, candidate.Version, StringComparison.OrdinalIgnoreCase))
            return; // One retained version compared with itself has no window to compete with.

        if (!samePolicy)
        {
            findings.Add(new("different-policy-lineage", AccountingPolicyComparisonSeverityDto.Info,
                $"Policy '{candidate.PolicyId}' is not a version of '{baseline.PolicyId}'. Which one posting uses depends on scope, default flag and effective date, not on this comparison."));
        }

        var sameScope = SameScope(baseline, candidate);
        if (!sameScope && !ScopesIntersect(baseline, candidate))
        {
            findings.Add(new("scope-differs", AccountingPolicyComparisonSeverityDto.Info,
                "The versions are scoped to disjoint postings, so both can remain in force. Effective-window checks were not applied."));
            return;
        }

        if (!sameScope)
        {
            findings.Add(new("scope-differs", AccountingPolicyComparisonSeverityDto.Info,
                "The versions are scoped differently, but some postings fall within both scopes. Effective-window checks apply to those postings; the more specific scope ranks first."));
        }

        if (sameScope && candidate.EffectiveFrom < baseline.EffectiveFrom)
        {
            findings.Add(new("candidate-backdated", AccountingPolicyComparisonSeverityDto.Warning,
                $"The candidate takes effect on {Date(candidate.EffectiveFrom)}, before the baseline ({Date(baseline.EffectiveFrom)}). Journals already posted keep their recorded versions; new postings dated in that window would resolve to whichever version ranks first."));
        }

        if (Overlaps(baseline, candidate))
        {
            // Mirrors AccountingPolicyService.SameRank: equal scope specificity, default flag and
            // effective-from date tie, even when the scoped dimensions themselves differ.
            var tie = ScopeSpecificity(baseline) == ScopeSpecificity(candidate)
                      && baseline.EffectiveFrom == candidate.EffectiveFrom
                      && baseline.IsDefault == candidate.IsDefault;
            findings.Add(tie
                ? new("effective-window-tie", AccountingPolicyComparisonSeverityDto.Critical,
                    $"Both versions apply to some postings with equal scope specificity, default flag and effective-from date ({Date(candidate.EffectiveFrom)}). Policy resolution is ambiguous for those postings and selects neither; end the baseline, narrow a scope or change the candidate's effective date.")
                : new("effective-window-overlap", AccountingPolicyComparisonSeverityDto.Warning,
                    $"The effective windows overlap ({Window(baseline)} and {Window(candidate)}). For postings within both scopes, the more specific scope, then the default flag, then the later effective-from date is selected."));
        }
        else if (sameScope && Gap(baseline, candidate) is { } gap)
        {
            findings.Add(new("effective-window-gap", AccountingPolicyComparisonSeverityDto.Warning,
                $"Neither version applies from {Date(gap.From)} to {Date(gap.To)}. Postings dated in that gap resolve to another policy or are refused."));
        }
    }

    // ------------------------------------------------------------------ rule level

    private static IReadOnlyList<AccountingPolicyRuleComparisonDto> CompareRules(AccountingPolicyDto baseline, AccountingPolicyDto candidate)
    {
        var baselineRules = IndexRules(baseline);
        var candidateRules = IndexRules(candidate);
        var ids = baselineRules.Keys.Concat(candidateRules.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase);

        var result = new List<AccountingPolicyRuleComparisonDto>();
        foreach (var id in ids)
        {
            baselineRules.TryGetValue(id, out var before);
            candidateRules.TryGetValue(id, out var after);
            if (before is null)
            {
                var (effect, notes) = AddedRuleGovernance(after!);
                result.Add(new(after!.RuleId, AccountingPolicyRuleChangeKindDto.Added, null, after, [], effect, notes));
                continue;
            }

            if (after is null)
            {
                result.Add(new(before.RuleId, AccountingPolicyRuleChangeKindDto.Removed, before, null, [], AccountingPolicyGovernanceEffectDto.None, []));
                continue;
            }

            var changes = CompareRuleFields(before, after);
            var (governance, governanceNotes) = ModifiedRuleGovernance(before, after);
            result.Add(new(after.RuleId,
                changes.Count == 0 ? AccountingPolicyRuleChangeKindDto.Unchanged : AccountingPolicyRuleChangeKindDto.Modified,
                before, after, changes, governance, governanceNotes));
        }

        return result;
    }

    private static Dictionary<string, AccountingPolicyRuleDto> IndexRules(AccountingPolicyDto policy)
    {
        var index = new Dictionary<string, AccountingPolicyRuleDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in policy.RulePack?.Rules ?? [])
        {
            // Retained packs are normalized with unique rule ids; a duplicate would make every
            // selection naming it ambiguous, which the routing section reports.
            index.TryAdd(rule.RuleId.Trim(), rule);
        }

        return index;
    }

    private static List<AccountingPolicyFieldChangeDto> CompareRuleFields(AccountingPolicyRuleDto before, AccountingPolicyRuleDto after)
    {
        var changes = new List<AccountingPolicyFieldChangeDto>();
        Field(changes, nameof(AccountingPolicyRuleDto.TreatmentKind), before.TreatmentKind.ToString(), after.TreatmentKind.ToString());
        Field(changes, nameof(AccountingPolicyRuleDto.RuleVersion), TextPrimitives.NormalizeOptional(before.RuleVersion), TextPrimitives.NormalizeOptional(after.RuleVersion));
        Field(changes, nameof(AccountingPolicyRuleDto.SourceEventType), TextPrimitives.NormalizeOptional(before.SourceEventType), TextPrimitives.NormalizeOptional(after.SourceEventType));
        Field(changes, nameof(AccountingPolicyRuleDto.JournalTemplateId), TextPrimitives.NormalizeOptional(before.JournalTemplateId), TextPrimitives.NormalizeOptional(after.JournalTemplateId));
        Field(changes, nameof(AccountingPolicyRuleDto.RequiresEvidence), Bool(before.RequiresEvidence), Bool(after.RequiresEvidence));
        Field(changes, nameof(AccountingPolicyRuleDto.RequiresApproval), Bool(before.RequiresApproval), Bool(after.RequiresApproval));
        Field(changes, nameof(AccountingPolicyRuleDto.AllowsAutoPosting), Bool(before.AllowsAutoPosting), Bool(after.AllowsAutoPosting));
        Field(changes, nameof(AccountingPolicyRuleDto.Description), TextPrimitives.NormalizeOptional(before.Description), TextPrimitives.NormalizeOptional(after.Description));
        Field(changes, nameof(AccountingPolicyRuleDto.Tags), Tags(before.Tags), Tags(after.Tags));
        return changes;
    }

    private static bool SameDefinition(AccountingPolicyRuleDto before, AccountingPolicyRuleDto after)
        => string.Equals(before.RuleId.Trim(), after.RuleId.Trim(), StringComparison.OrdinalIgnoreCase)
           && CompareRuleFields(before, after).Count == 0;

    private static (AccountingPolicyGovernanceEffectDto Effect, IReadOnlyList<string> Notes) AddedRuleGovernance(AccountingPolicyRuleDto rule)
    {
        var notes = new List<string>();
        if (rule.AllowsAutoPosting)
            notes.Add("New rule allows automatic posting.");
        if (!rule.RequiresApproval)
            notes.Add("New rule does not require approval.");
        if (!rule.RequiresEvidence)
            notes.Add("New rule does not require evidence.");
        return (notes.Count > 0 ? AccountingPolicyGovernanceEffectDto.Relaxed : AccountingPolicyGovernanceEffectDto.None, notes);
    }

    private static (AccountingPolicyGovernanceEffectDto Effect, IReadOnlyList<string> Notes) ModifiedRuleGovernance(
        AccountingPolicyRuleDto before,
        AccountingPolicyRuleDto after)
    {
        var relaxed = new List<string>();
        var tightened = new List<string>();
        Control(before.RequiresApproval, after.RequiresApproval, "Approval", relaxed, tightened);
        Control(before.RequiresEvidence, after.RequiresEvidence, "Evidence", relaxed, tightened);
        // Automatic posting is a permission, so turning it on relaxes the control.
        Control(!before.AllowsAutoPosting, !after.AllowsAutoPosting, "Manual posting", relaxed, tightened,
            relaxedText: "Automatic posting is now allowed.", tightenedText: "Automatic posting is no longer allowed.");

        var effect = (relaxed.Count > 0, tightened.Count > 0) switch
        {
            (true, true) => AccountingPolicyGovernanceEffectDto.Mixed,
            (true, false) => AccountingPolicyGovernanceEffectDto.Relaxed,
            (false, true) => AccountingPolicyGovernanceEffectDto.Tightened,
            _ => AccountingPolicyGovernanceEffectDto.None
        };
        return (effect, relaxed.Concat(tightened).ToArray());
    }

    private static void Control(bool requiredBefore, bool requiredAfter, string name, List<string> relaxed, List<string> tightened,
        string? relaxedText = null, string? tightenedText = null)
    {
        if (requiredBefore && !requiredAfter)
            relaxed.Add(relaxedText ?? $"{name} is no longer required.");
        else if (!requiredBefore && requiredAfter)
            tightened.Add(tightenedText ?? $"{name} is now required.");
    }

    private static void AddRuleFindings(AccountingPolicyRuleComparisonDto rule, List<AccountingPolicyComparisonFindingDto> findings)
    {
        if (rule.GovernanceEffect is AccountingPolicyGovernanceEffectDto.Relaxed or AccountingPolicyGovernanceEffectDto.Mixed)
        {
            findings.Add(new("governance-relaxed", AccountingPolicyComparisonSeverityDto.Warning,
                $"Rule '{rule.RuleId}' loosens posting controls: {string.Join(" ", rule.GovernanceChanges)}", rule.RuleId));
        }

        if (rule.Change == AccountingPolicyRuleChangeKindDto.Modified
            && !rule.FieldChanges.Any(static change => change.Field == nameof(AccountingPolicyRuleDto.RuleVersion)))
        {
            findings.Add(new("rule-changed-without-new-version", AccountingPolicyComparisonSeverityDto.Warning,
                $"Rule '{rule.RuleId}' changed ({string.Join(", ", rule.FieldChanges.Select(static change => change.Field))}) but kept rule version '{rule.Candidate!.RuleVersion}'. Journal lineage records the rule version, so two different definitions would share one version.",
                rule.RuleId));
        }

        if (rule.Change == AccountingPolicyRuleChangeKindDto.Removed)
        {
            findings.Add(new("rule-removed", AccountingPolicyComparisonSeverityDto.Info,
                $"Rule '{rule.RuleId}' is not in the candidate. Journals already posted under it keep it as their recorded rule.", rule.RuleId));
        }
    }

    private static void AddDuplicateApplicabilityFindings(AccountingPolicyDto candidate, List<AccountingPolicyComparisonFindingDto> findings)
    {
        var duplicates = (candidate.RulePack?.Rules ?? [])
            .Where(static rule => !string.IsNullOrWhiteSpace(rule.SourceEventType))
            .GroupBy(static rule => (rule.TreatmentKind, Source: rule.SourceEventType!.Trim().ToUpperInvariant()))
            .Where(static group => group.Count() > 1);
        foreach (var group in duplicates)
        {
            var ids = group.Select(static rule => rule.RuleId).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            findings.Add(new("candidate-duplicate-applicability", AccountingPolicyComparisonSeverityDto.Critical,
                $"Rules {string.Join(", ", ids)} share treatment {group.Key.TreatmentKind} and source event type '{group.First().SourceEventType!.Trim()}'. Only an explicit rule id can select one of them; selection by treatment or source is ambiguous.",
                ids[0], group.First().SourceEventType!.Trim()));
        }
    }

    // ------------------------------------------------------------------ routing

    private static IReadOnlyList<string> SourceEventTypes(
        AccountingPolicyDto baseline,
        AccountingPolicyDto candidate,
        IEnumerable<string>? additional)
        => (baseline.RulePack?.Rules ?? []).Select(static rule => rule.SourceEventType)
            .Concat((candidate.RulePack?.Rules ?? []).Select(static rule => rule.SourceEventType))
            .Concat(additional ?? [])
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value!.Trim())
            // Exact spellings stay distinct: automatic-posting authority matches the source event
            // type case-sensitively, so a casing change can grant or withdraw it.
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ThenBy(static value => value, StringComparer.Ordinal)
            .ToArray();

    private static AccountingPolicyRoutingImpactDto Route(AccountingPolicyDto baseline, AccountingPolicyDto candidate, string sourceEventType)
    {
        var request = new AccountingPolicyRuleSelectionRequestDto(SourceEventType: sourceEventType);
        var before = AccountingPolicyRuleSelector.Select(baseline, request);
        var after = AccountingPolicyRuleSelector.Select(candidate, request);
        var change = (before.IsSelected, after.IsSelected) switch
        {
            (true, true) when SameDefinition(before.Rule!, after.Rule!) => AccountingPolicyRoutingChangeDto.Unchanged,
            (true, true) when string.Equals(before.Rule!.RuleId, after.Rule!.RuleId, StringComparison.OrdinalIgnoreCase) => AccountingPolicyRoutingChangeDto.RuleRevised,
            (true, true) => AccountingPolicyRoutingChangeDto.Rerouted,
            (true, false) => AccountingPolicyRoutingChangeDto.NewlyUnresolved,
            (false, true) => AccountingPolicyRoutingChangeDto.NewlyResolved,
            _ => AccountingPolicyRoutingChangeDto.StillUnresolved
        };

        var explanation = change switch
        {
            AccountingPolicyRoutingChangeDto.Unchanged => $"Both versions route '{sourceEventType}' to rule '{after.Rule!.RuleId}' with the same definition.",
            AccountingPolicyRoutingChangeDto.RuleRevised => $"Both versions route '{sourceEventType}' to rule '{after.Rule!.RuleId}', but the rule definition changed.",
            AccountingPolicyRoutingChangeDto.Rerouted => $"'{sourceEventType}' moves from rule '{before.Rule!.RuleId}' to rule '{after.Rule!.RuleId}'.",
            AccountingPolicyRoutingChangeDto.NewlyUnresolved => $"'{sourceEventType}' routes to rule '{before.Rule!.RuleId}' under the baseline but is {after.Outcome} under the candidate: {after.Reason}",
            AccountingPolicyRoutingChangeDto.NewlyResolved => $"'{sourceEventType}' is {before.Outcome} under the baseline and routes to rule '{after.Rule!.RuleId}' under the candidate.",
            _ => $"Neither version routes '{sourceEventType}' (baseline {before.Outcome}, candidate {after.Outcome})."
        };

        return new AccountingPolicyRoutingImpactDto(
            sourceEventType,
            before,
            after,
            change,
            AuthorizesAutomaticPosting(baseline, sourceEventType),
            AuthorizesAutomaticPosting(candidate, sourceEventType),
            explanation);
    }

    private static bool AuthorizesAutomaticPosting(AccountingPolicyDto policy, string sourceEventType)
    {
        try
        {
            AccountingPolicyRuleSelector.RequireAutomaticPostingRule(policy, sourceEventType);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static void AddRoutingFindings(AccountingPolicyRoutingImpactDto impact, List<AccountingPolicyComparisonFindingDto> findings)
    {
        if (impact.Candidate.Outcome == AccountingPolicyRuleSelectionOutcomeDto.Ambiguous)
        {
            findings.Add(new("candidate-routing-ambiguous", AccountingPolicyComparisonSeverityDto.Critical,
                $"Under the candidate, '{impact.SourceEventType}' matches {string.Join(", ", impact.Candidate.CandidateRuleIds)}. Posting that names only the source event type is refused until one rule is unique or callers name a treatment or rule id.",
                SourceEventType: impact.SourceEventType));
        }
        else if (impact.Change == AccountingPolicyRoutingChangeDto.NewlyUnresolved)
        {
            findings.Add(new("routing-newly-unresolved", AccountingPolicyComparisonSeverityDto.Critical,
                impact.Explanation, impact.Baseline.Rule?.RuleId, impact.SourceEventType));
        }

        if (impact.Candidate.Basis == AccountingPolicyRuleSelectionBasisDto.SinglePackDefault
            && impact.Baseline.Basis != AccountingPolicyRuleSelectionBasisDto.SinglePackDefault)
        {
            findings.Add(new("routes-to-catch-all", AccountingPolicyComparisonSeverityDto.Warning,
                $"Under the candidate, '{impact.SourceEventType}' only reaches the pack's catch-all rule '{impact.Candidate.Rule!.RuleId}'. The catch-all never authorizes automatic posting.",
                impact.Candidate.Rule!.RuleId, impact.SourceEventType));
        }

        if (!impact.BaselineAuthorizesAutomaticPosting && impact.CandidateAuthorizesAutomaticPosting)
        {
            findings.Add(new("automatic-posting-granted", AccountingPolicyComparisonSeverityDto.Warning,
                $"The candidate grants automatic posting for '{impact.SourceEventType}' through rule '{impact.Candidate.Rule?.RuleId}'; the baseline does not.",
                impact.Candidate.Rule?.RuleId, impact.SourceEventType));
        }
        else if (impact.BaselineAuthorizesAutomaticPosting && !impact.CandidateAuthorizesAutomaticPosting)
        {
            findings.Add(new("automatic-posting-withdrawn", AccountingPolicyComparisonSeverityDto.Info,
                $"The candidate no longer grants automatic posting for '{impact.SourceEventType}'; those events need a reviewed posting.",
                impact.Baseline.Rule?.RuleId, impact.SourceEventType));
        }
    }

    // ------------------------------------------------------------------ helpers

    private static AccountingPolicyVersionReferenceDto Reference(AccountingPolicyDto policy)
        => new(policy.PolicyId, policy.Version, policy.AccountingBasis, policy.EffectiveFrom, policy.EffectiveTo, policy.IsDefault,
            policy.RulePack?.RulePackId, policy.RulePack?.RulePackVersion, policy.RulePack?.Rules.Count ?? 0,
            policy.FundProfileId, policy.FundStructureNodeId, policy.InstrumentId, policy.SourceEventId);

    private static bool SameScope(AccountingPolicyDto left, AccountingPolicyDto right)
        => string.Equals(TextPrimitives.NormalizeOptional(left.FundProfileId), TextPrimitives.NormalizeOptional(right.FundProfileId), StringComparison.OrdinalIgnoreCase)
           && left.FundStructureNodeId == right.FundStructureNodeId
           && string.Equals(TextPrimitives.NormalizeOptional(left.InstrumentId), TextPrimitives.NormalizeOptional(right.InstrumentId), StringComparison.OrdinalIgnoreCase)
           && left.SourceEventId == right.SourceEventId;

    /// <summary>True when some posting satisfies both scopes: each dimension is unconstrained on one side or equal.</summary>
    private static bool ScopesIntersect(AccountingPolicyDto left, AccountingPolicyDto right)
        => CompatibleText(left.FundProfileId, right.FundProfileId)
           && Compatible(left.FundStructureNodeId, right.FundStructureNodeId)
           && CompatibleText(left.InstrumentId, right.InstrumentId)
           && Compatible(left.SourceEventId, right.SourceEventId);

    private static bool CompatibleText(string? left, string? right)
        => TextPrimitives.NormalizeOptional(left) is not { } l
           || TextPrimitives.NormalizeOptional(right) is not { } r
           || string.Equals(l, r, StringComparison.OrdinalIgnoreCase);

    private static bool Compatible(Guid? left, Guid? right) => left is null || right is null || left == right;

    /// <summary>Counts constrained scope dimensions, as <c>AccountingPolicyService</c> ranks them.</summary>
    private static int ScopeSpecificity(AccountingPolicyDto policy)
        => (TextPrimitives.NormalizeOptional(policy.FundProfileId) is null ? 0 : 1)
           + (policy.FundStructureNodeId.HasValue ? 1 : 0)
           + (TextPrimitives.NormalizeOptional(policy.InstrumentId) is null ? 0 : 1)
           + (policy.SourceEventId.HasValue ? 1 : 0);

    private static bool Overlaps(AccountingPolicyDto left, AccountingPolicyDto right)
        => left.EffectiveFrom <= (right.EffectiveTo ?? DateOnly.MaxValue)
           && right.EffectiveFrom <= (left.EffectiveTo ?? DateOnly.MaxValue);

    private static (DateOnly From, DateOnly To)? Gap(AccountingPolicyDto baseline, AccountingPolicyDto candidate)
    {
        var (first, second) = baseline.EffectiveFrom <= candidate.EffectiveFrom ? (baseline, candidate) : (candidate, baseline);
        if (first.EffectiveTo is not { } end || end == DateOnly.MaxValue)
            return null;
        var gapStart = end.AddDays(1);
        return gapStart < second.EffectiveFrom ? (gapStart, second.EffectiveFrom.AddDays(-1)) : null;
    }

    private static void Field(List<AccountingPolicyFieldChangeDto> changes, string field, string? before, string? after, bool ignoreCase = false)
    {
        if (!string.Equals(before, after, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            changes.Add(new AccountingPolicyFieldChangeDto(field, before, after));
    }

    private static string Bool(bool value) => value ? "true" : "false";

    private static string? Date(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Window(AccountingPolicyDto policy) => $"{Date(policy.EffectiveFrom)}..{Date(policy.EffectiveTo) ?? "open"}";

    private static string? Tags(IReadOnlyList<string>? tags)
        => tags is null || tags.Count == 0
            ? null
            : string.Join(",", tags.Select(static tag => tag.Trim()).Where(static tag => tag.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase));
}
