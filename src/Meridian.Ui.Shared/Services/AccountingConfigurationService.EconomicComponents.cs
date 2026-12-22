using Meridian.FinancialOperations.Ledger;
using Meridian.Contracts.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Economic-component posting: a rule maps the measured parts of one event (principal, interest,
/// accrued interest, commission, fee) to accounts without measuring them itself.
/// </summary>
/// <remarks>
/// Controls, all critical so the dry run produces no journal lines:
/// <list type="bullet">
/// <item>An unsupported, duplicated, negative or over-precise component is rejected.</item>
/// <item>A component the selected rule posts but the event did not supply is missing, never zero.</item>
/// <item>A non-zero component the event supplied but the selected rule does not post is unmapped.
/// Without this check a commission or fee would silently drop out of a journal that still balances
/// whenever the rule's cash line uses the component total.</item>
/// </list>
/// Balance still applies on top: debits and credits must agree after the components are mapped.
/// </remarks>
public sealed partial class AccountingConfigurationService
{
    /// <summary>A fund rule may change account paths, but cannot change or omit a source measurement.</summary>
    public static ActivityJournalPreview PreviewMeasuredActivity(
        AccountingConfigurationWorkspaceDto workspace, ActivityJournalPreview draft, DateOnly effectiveDate,
        string actor, LedgerDimensionSetDto dimensions, string? instrument, string correlationId)
    {
        if (draft.ReviewReason is not null || draft.JournalLines.Count == 0)
            return draft;

        var request = new RuleDryRunRequestDto(workspace.FundProfileId,
            draft.Classification == MeasuredActivityJournal.Purchase ? "SecurityPurchaseSettled" : "LoanPaymentReceived",
            Math.Abs(draft.Cash.Amount!.Value), draft.Cash.Currency!, effectiveDate, actor, workspace.LedgerBookId,
            dimensions, InstrumentSymbol: instrument, CorrelationId: correlationId,
            EconomicComponents: draft.Components.ToDictionary(c => c.ComponentId, c => c.Amount!.Value));
        var result = DryRunAgainst(workspace, request);
        var selected = result.RuleMatches.FirstOrDefault(m => m.IsMatched && m.RuleId == result.SelectedRuleId);
        var issue = result.ValidationIssues.FirstOrDefault(i => i.Severity == AccountingConfigurationValidationSeverityDto.Critical);
        var lines = result.GeneratedPostingLines;
        var ruleId = selected is null ? "unresolved" : $"{selected.RuleId}/{selected.RuleVersion}";
        var rule = workspace.PostingRules.FirstOrDefault(r => r.RuleId == selected?.RuleId && r.RuleVersion == selected?.RuleVersion);
        var sourceCash = lines.Any(line => line.EconomicComponentId is null && rule?.Formulas.Any(f =>
            f.Kind == AccountingRuleFormulaKindDto.SourceAmount
            && string.Equals(f.FormulaId, line.AmountFormulaId, StringComparison.OrdinalIgnoreCase)) == true);
        if (!sourceCash || issue is not null || selected is null || !result.IsPostingBalanced || lines.Count != draft.JournalLines.Count
            || draft.JournalLines.Any(expected => lines.Count(line =>
                line.EconomicComponentId == expected.EconomicComponentId && line.Side == expected.Side
                && line.Amount == expected.Amount && line.Currency == expected.Currency) != 1))
            return draft with
            {
                RuleId = ruleId,
                ReviewReason = issue?.Message ?? "The selected rule must map every measurement and the observed cash once.",
                JournalLines = []
            };

        return draft with { RuleId = ruleId, JournalLines = lines };
    }

    private static IReadOnlyList<AccountingConfigurationValidationIssueDto> ValidateDryRunEconomicComponents(
        PostingRuleDto? selectedRule,
        RuleDryRunRequestDto request)
    {
        var issues = new List<AccountingConfigurationValidationIssueDto>();
        // Components measured by a server calculation (for example a bond settlement receipt) reach every
        // rule for that event. A rule that maps none of them is a pre-component rule: the calculation's own
        // posting guard governs its journal, so the components are ignored entirely (not validated, not
        // reported as unmapped). A rule that maps any of them must map all of them, validly.
        if (request.EconomicComponentSource is not null
            && (selectedRule is null || (ReferencedEconomicComponents(selectedRule).Count == 0 && !UsesEconomicComponentTotal(selectedRule))))
        {
            return issues;
        }

        var supplied = request.EconomicComponents ?? new Dictionary<string, decimal>();
        var currency = NormalizeCurrency(request.Currency);
        var canonicalSupplied = new Dictionary<string, decimal>(StringComparer.Ordinal);

        foreach (var (key, amount) in supplied.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            var canonical = AccountingEconomicComponents.Canonicalize(key);
            if (canonical is null)
            {
                issues.Add(Issue(
                    "rule-dry-run.economic-component-unknown",
                    AccountingConfigurationValidationSeverityDto.Critical,
                    $"Economic component '{key}' is not a supported component. Supported: {string.Join(", ", AccountingEconomicComponents.Definitions.Select(static d => d.ComponentId))}.",
                    key,
                    "Send only supported component ids. A new component needs a reviewed code change because it adds a financial meaning."));
                continue;
            }

            if (!canonicalSupplied.TryAdd(canonical, amount))
            {
                issues.Add(Issue(
                    "rule-dry-run.economic-component-duplicate",
                    AccountingConfigurationValidationSeverityDto.Critical,
                    $"Economic component '{canonical}' is supplied more than once with different spellings.",
                    canonical,
                    "Send each component once."));
                continue;
            }

            if (amount < 0m)
            {
                issues.Add(Issue(
                    "rule-dry-run.economic-component-negative",
                    AccountingConfigurationValidationSeverityDto.Critical,
                    $"Economic component '{canonical}' is negative ({amount}). Components are unsigned magnitudes; the rule's line side gives the direction.",
                    canonical,
                    "Send the component's absolute amount and post it through a rule whose line side matches the event's direction."));
            }
            else if (LedgerCurrencyRounding.RoundCurrency(amount, currency) != amount)
            {
                issues.Add(Issue(
                    "rule-dry-run.economic-component-precision",
                    AccountingConfigurationValidationSeverityDto.Critical,
                    $"Economic component '{canonical}' ({amount}) has more precision than {currency} minor units allow.",
                    canonical,
                    "Round the component in its calculation owner before posting; the posting rule does not round measured amounts."));
            }
        }

        if (selectedRule is null)
        {
            return issues;
        }

        var referenced = ReferencedEconomicComponents(selectedRule);
        var usesTotal = UsesEconomicComponentTotal(selectedRule);
        if (usesTotal && canonicalSupplied.Count == 0)
        {
            issues.Add(Issue(
                "rule-dry-run.economic-component-total-unavailable",
                AccountingConfigurationValidationSeverityDto.Critical,
                $"Posting rule '{selectedRule.RuleId}' posts the total of the event's economic components, but the event supplied none.",
                selectedRule.RuleId,
                "Supply the event's measured components, or use a source-amount formula for an event without components."));
        }

        foreach (var component in referenced.Where(component => !canonicalSupplied.ContainsKey(component)))
        {
            issues.Add(Issue(
                "rule-dry-run.economic-component-missing",
                AccountingConfigurationValidationSeverityDto.Critical,
                $"Posting rule '{selectedRule.RuleId}' posts economic component '{component}', but the event did not supply it. A missing component is not zero.",
                component,
                "Supply the measured component from its calculation owner, or supply 0 when the event has none of it."));
        }

        foreach (var (component, amount) in canonicalSupplied.Where(pair => pair.Value != 0m && !referenced.Contains(pair.Key)))
        {
            issues.Add(Issue(
                "rule-dry-run.economic-component-unmapped",
                AccountingConfigurationValidationSeverityDto.Critical,
                $"The event supplied economic component '{component}' ({amount}), but posting rule '{selectedRule.RuleId}' has no line for it, so the amount would be left out of the journal.",
                component,
                "Select or configure a rule with a generated posting line for this component."));
        }

        return issues;
    }

    /// <summary>Canonical component ids the rule's generated lines post through EconomicComponent formulas.</summary>
    private static HashSet<string> ReferencedEconomicComponents(PostingRuleDto rule)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in rule.GeneratedPostings)
        {
            if (FindEconomicComponentFormula(line.AmountFormulaId, rule.Formulas) is { } formula
                && AccountingEconomicComponents.Canonicalize(formula.FormulaId) is { } canonical)
            {
                referenced.Add(canonical);
            }
        }

        return referenced;
    }

    private static bool UsesEconomicComponentTotal(PostingRuleDto rule)
        => rule.GeneratedPostings.Any(line => rule.Formulas.Any(formula =>
            formula.Kind == AccountingRuleFormulaKindDto.EconomicComponentTotal &&
            string.Equals(formula.FormulaId?.Trim(), line.AmountFormulaId?.Trim(), StringComparison.OrdinalIgnoreCase)));

    private static decimal ResolveEconomicComponentTotal(IReadOnlyDictionary<string, decimal>? economicComponents)
        => economicComponents is null
            ? 0m
            : economicComponents.Where(static pair => AccountingEconomicComponents.IsSupported(pair.Key)).Sum(static pair => pair.Value);

    /// <summary>The component a generated line posts, when its formula is an EconomicComponent formula.</summary>
    private static string? EconomicComponentIdFor(string? formulaId, IReadOnlyList<AccountingRuleFormulaDto> formulas)
        => FindEconomicComponentFormula(formulaId, formulas) is { } formula
            ? AccountingEconomicComponents.Canonicalize(formula.FormulaId)
            : null;

    private static AccountingRuleFormulaDto? FindEconomicComponentFormula(
        string? formulaId,
        IReadOnlyList<AccountingRuleFormulaDto> formulas)
        => formulas.FirstOrDefault(item =>
            item.Kind == AccountingRuleFormulaKindDto.EconomicComponent &&
            string.Equals(item.FormulaId?.Trim(), formulaId?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool IsZeroEconomicComponent(
        GeneratedPostingLineDto line,
        IReadOnlyList<AccountingRuleFormulaDto> formulas,
        IReadOnlyDictionary<string, decimal>? economicComponents)
    {
        if (FindEconomicComponentFormula(line.AmountFormulaId, formulas) is { } formula)
        {
            return AccountingEconomicComponents.ResolveAmount(formula.FormulaId, economicComponents) == 0m;
        }

        return formulas.Any(item => item.Kind == AccountingRuleFormulaKindDto.EconomicComponentTotal &&
                                    string.Equals(item.FormulaId?.Trim(), line.AmountFormulaId?.Trim(), StringComparison.OrdinalIgnoreCase))
               && economicComponents is { Count: > 0 }
               && ResolveEconomicComponentTotal(economicComponents) == 0m;
    }

    /// <summary>
    /// Records which component produced a line in the generated line's description, so a reviewer can tell
    /// principal from interest in the dry run and candidate preview. The line's formula id carries the same
    /// fact. The posted journal does not keep per-line descriptions yet (every ledger line takes the journal
    /// description), so per-line component lineage on the immutable journal is a separate, deferred change.
    /// </summary>
    private static string? StampEconomicComponent(
        string? description,
        string formulaId,
        IReadOnlyList<AccountingRuleFormulaDto> formulas)
    {
        if (FindEconomicComponentFormula(formulaId, formulas) is null
            || AccountingEconomicComponents.Canonicalize(formulaId) is not { } canonical)
        {
            return description;
        }

        var tag = $"[{canonical}]";
        if (string.IsNullOrWhiteSpace(description))
        {
            var displayName = AccountingEconomicComponents.Definitions.First(d => d.ComponentId == canonical).DisplayName;
            return $"{displayName} {tag}";
        }

        return description.Contains(tag, StringComparison.Ordinal) ? description : $"{description.Trim()} {tag}";
    }

    private static IEnumerable<AccountingConfigurationValidationIssueDto> ValidateEconomicComponentFormulas(PostingRuleDto rule)
    {
        foreach (var formula in rule.Formulas.Where(static formula =>
                     formula.Kind == AccountingRuleFormulaKindDto.EconomicComponent &&
                     !string.IsNullOrWhiteSpace(formula.FormulaId)))
        {
            if (!AccountingEconomicComponents.IsSupported(formula.FormulaId))
            {
                yield return Issue(
                    "posting-rule.economic-component-unsupported",
                    AccountingConfigurationValidationSeverityDto.Critical,
                    $"Formula '{formula.FormulaId}' on rule '{rule.RuleId}' is an economic-component formula, but its id is not a supported component.",
                    formula.FormulaId,
                    $"Name the formula after a supported component: {string.Join(", ", AccountingEconomicComponents.Definitions.Select(static d => d.ComponentId))}.");
            }
        }

        foreach (var allocation in rule.Allocations)
        {
            var weightFormula = rule.Formulas.FirstOrDefault(item =>
                string.Equals(item.FormulaId?.Trim(), allocation.FormulaId?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (weightFormula?.Kind is AccountingRuleFormulaKindDto.EconomicComponent or AccountingRuleFormulaKindDto.EconomicComponentTotal)
            {
                yield return Issue(
                    "posting-rule.allocation-economic-component",
                    AccountingConfigurationValidationSeverityDto.Critical,
                    $"Allocation '{allocation.AllocationRuleId}' on rule '{rule.RuleId}' uses an economic component as its weight.",
                    allocation.AllocationRuleId,
                    "Allocation weights describe how to split a line, not a measured amount. Use a fixed, percentage or residual weight.");
            }
        }
    }
}
