using Meridian.Contracts.Ledger;

namespace Meridian.FinancialOperations.Ledger;

/// <summary>
/// The single, deterministic way to choose a rule from a resolved accounting policy's rule pack.
/// </summary>
/// <remarks>
/// <para>
/// Precedence, applied in order; the first step that names at least one rule decides:
/// </para>
/// <list type="number">
/// <item>An explicit rule id must exist in the pack. It is never substituted, and it must agree with
/// any requested treatment kind and source event type (otherwise <see cref="AccountingPolicyRuleSelectionOutcomeDto.Conflicting"/>),
/// unless it comes from a validated typed rule-pack reference, which binds by rule id.</item>
/// <item>Rules matching both the requested treatment kind and source event type.</item>
/// <item>Rules matching the requested treatment kind.</item>
/// <item>Rules matching the requested source event type.</item>
/// <item>When nothing matched and the pack holds exactly one rule, that rule is the policy's
/// catch-all treatment and is reported as <see cref="AccountingPolicyRuleSelectionBasisDto.SinglePackDefault"/>.</item>
/// </list>
/// <para>
/// A step that names more than one rule is <see cref="AccountingPolicyRuleSelectionOutcomeDto.Ambiguous"/>:
/// pack order is not precedence, and a later step is not consulted to break the tie. Before this
/// selector, the journal-draft service returned the first rule of the pack whenever a requested rule
/// id was missing or several rules matched, which stamped an unrelated rule's lineage on the draft.
/// </para>
/// </remarks>
public static class AccountingPolicyRuleSelector
{
    public static AccountingPolicyRuleSelectionDto Select(
        AccountingPolicyDto policy,
        AccountingPolicyRuleSelectionRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(request);

        var normalized = request with
        {
            RuleId = Normalize(request.RuleId),
            SourceEventType = Normalize(request.SourceEventType)
        };
        var rules = policy.RulePack?.Rules ?? [];

        if (normalized.RuleId is { } ruleId)
        {
            var named = rules.Where(rule => string.Equals(rule.RuleId, ruleId, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (named.Length == 0)
                return Result(policy, normalized, AccountingPolicyRuleSelectionOutcomeDto.NoMatch, AccountingPolicyRuleSelectionBasisDto.None, null, [],
                    $"Rule '{ruleId}' is not in rule pack '{policy.RulePack?.RulePackId}' of policy {policy.PolicyId}/{policy.Version}; no other rule is substituted.");
            if (named.Length > 1)
                return Result(policy, normalized, AccountingPolicyRuleSelectionOutcomeDto.Ambiguous, AccountingPolicyRuleSelectionBasisDto.ExplicitRuleId, null, named,
                    $"Rule id '{ruleId}' appears more than once in the pack.");

            var rule = named[0];
            if (normalized.RuleIdFromValidatedRulePackReference)
                return Result(policy, normalized, AccountingPolicyRuleSelectionOutcomeDto.Selected, AccountingPolicyRuleSelectionBasisDto.ExplicitRuleId, rule, named,
                    $"Rule '{rule.RuleId}' is named by the validated rule-pack reference.");

            var contradictions = new List<string>();
            if (normalized.TreatmentKind is { } treatment && rule.TreatmentKind != treatment)
                contradictions.Add($"treatment {rule.TreatmentKind} differs from requested {treatment}");
            if (normalized.SourceEventType is { } source && !SourceMatches(rule, source))
                contradictions.Add($"source event type '{rule.SourceEventType ?? "(none)"}' differs from requested '{source}'");
            return contradictions.Count > 0
                ? Result(policy, normalized, AccountingPolicyRuleSelectionOutcomeDto.Conflicting, AccountingPolicyRuleSelectionBasisDto.ExplicitRuleId, null, named,
                    $"Requested rule '{rule.RuleId}' {string.Join("; ", contradictions)}.")
                : Result(policy, normalized, AccountingPolicyRuleSelectionOutcomeDto.Selected, AccountingPolicyRuleSelectionBasisDto.ExplicitRuleId, rule, named,
                    $"Rule '{rule.RuleId}' was requested explicitly.");
        }

        if (normalized.TreatmentKind is { } kind && normalized.SourceEventType is { } eventType)
        {
            var both = rules.Where(rule => rule.TreatmentKind == kind && SourceMatches(rule, eventType)).ToArray();
            if (both.Length > 0)
                return Decide(policy, normalized, both, AccountingPolicyRuleSelectionBasisDto.TreatmentAndSourceEvent,
                    $"treatment {kind} and source event type '{eventType}'");
        }

        if (normalized.TreatmentKind is { } treatmentOnly)
        {
            var byTreatment = rules.Where(rule => rule.TreatmentKind == treatmentOnly).ToArray();
            if (byTreatment.Length > 0)
                return Decide(policy, normalized, byTreatment, AccountingPolicyRuleSelectionBasisDto.TreatmentKind, $"treatment {treatmentOnly}");
        }

        if (normalized.SourceEventType is { } sourceOnly)
        {
            var bySource = rules.Where(rule => SourceMatches(rule, sourceOnly)).ToArray();
            if (bySource.Length > 0)
                return Decide(policy, normalized, bySource, AccountingPolicyRuleSelectionBasisDto.SourceEventType, $"source event type '{sourceOnly}'");
        }

        if (rules.Count == 1)
            return Result(policy, normalized, AccountingPolicyRuleSelectionOutcomeDto.Selected, AccountingPolicyRuleSelectionBasisDto.SinglePackDefault, rules[0], [rules[0]],
                $"No rule matched the requested criteria; the pack's only rule '{rules[0].RuleId}' is the policy's catch-all treatment.");

        return Result(policy, normalized, AccountingPolicyRuleSelectionOutcomeDto.NoMatch, AccountingPolicyRuleSelectionBasisDto.None, null, [],
            rules.Count == 0
                ? $"Policy {policy.PolicyId}/{policy.Version} has no rule pack rules."
                : $"None of the {rules.Count} rules in policy {policy.PolicyId}/{policy.Version} matches the requested criteria, and pack order is not a default.");
    }

    /// <summary>
    /// Selects the one rule that authorizes evidence-backed automatic posting for an exact source event
    /// type. A catch-all default never authorizes automatic posting.
    /// </summary>
    /// <exception cref="InvalidOperationException">No unique, evidence-requiring, auto-posting rule exists.</exception>
    public static AccountingPolicyRuleDto RequireAutomaticPostingRule(AccountingPolicyDto policy, string sourceEventType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceEventType);
        // Automatic authority is matched on the exact source-event spelling.
        var exact = policy.RulePack?.Rules.Where(rule => rule.SourceEventType == sourceEventType).ToArray() ?? [];
        var selection = Select(policy, new AccountingPolicyRuleSelectionRequestDto(SourceEventType: sourceEventType));
        if (exact.Length != 1 || !selection.IsSelected
            || selection.Basis != AccountingPolicyRuleSelectionBasisDto.SourceEventType
            || !ReferenceEquals(selection.Rule, exact[0])
            || exact[0].RequiresApproval || !exact[0].AllowsAutoPosting || !exact[0].RequiresEvidence)
            throw new InvalidOperationException($"Source '{sourceEventType}' has no unique evidence-requiring rule authorizing automatic posting.");
        return exact[0];
    }

    private static AccountingPolicyRuleSelectionDto Decide(
        AccountingPolicyDto policy,
        AccountingPolicyRuleSelectionRequestDto request,
        IReadOnlyList<AccountingPolicyRuleDto> candidates,
        AccountingPolicyRuleSelectionBasisDto basis,
        string criterion)
        => candidates.Count == 1
            ? Result(policy, request, AccountingPolicyRuleSelectionOutcomeDto.Selected, basis, candidates[0], candidates,
                $"Rule '{candidates[0].RuleId}' is the only rule matching {criterion}.")
            : Result(policy, request, AccountingPolicyRuleSelectionOutcomeDto.Ambiguous, basis, null, candidates,
                $"{candidates.Count} rules match {criterion} ({string.Join(", ", candidates.Select(static rule => rule.RuleId))}); pack order is not precedence. Request a rule id or narrow the criteria.");

    private static AccountingPolicyRuleSelectionDto Result(
        AccountingPolicyDto policy,
        AccountingPolicyRuleSelectionRequestDto request,
        AccountingPolicyRuleSelectionOutcomeDto outcome,
        AccountingPolicyRuleSelectionBasisDto basis,
        AccountingPolicyRuleDto? rule,
        IReadOnlyList<AccountingPolicyRuleDto> candidates,
        string reason)
        => new(policy.PolicyId, policy.Version, policy.RulePack?.RulePackId, policy.RulePack?.RulePackVersion, request, outcome, basis, rule,
            candidates.Select(static candidate => candidate.RuleId).ToArray(), reason);

    private static bool SourceMatches(AccountingPolicyRuleDto rule, string sourceEventType)
        => string.Equals(rule.SourceEventType?.Trim(), sourceEventType, StringComparison.OrdinalIgnoreCase);

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
