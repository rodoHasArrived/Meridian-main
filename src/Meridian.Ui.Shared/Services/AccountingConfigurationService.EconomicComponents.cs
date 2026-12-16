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
    private static IReadOnlyList<AccountingConfigurationValidationIssueDto> ValidateDryRunEconomicComponents(
        PostingRuleDto? selectedRule,
        RuleDryRunRequestDto request)
    {
        var issues = new List<AccountingConfigurationValidationIssueDto>();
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

    private static AccountingRuleFormulaDto? FindEconomicComponentFormula(
        string? formulaId,
        IReadOnlyList<AccountingRuleFormulaDto> formulas)
        => formulas.FirstOrDefault(item =>
            item.Kind == AccountingRuleFormulaKindDto.EconomicComponent &&
            string.Equals(item.FormulaId?.Trim(), formulaId?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static decimal ResolveEconomicComponent(
        string formulaId,
        IReadOnlyDictionary<string, decimal>? economicComponents)
    {
        var canonical = AccountingEconomicComponents.Canonicalize(formulaId);
        if (canonical is null || economicComponents is null)
        {
            return 0m;
        }

        foreach (var (key, amount) in economicComponents)
        {
            if (string.Equals(AccountingEconomicComponents.Canonicalize(key), canonical, StringComparison.Ordinal))
            {
                return amount;
            }
        }

        return 0m;
    }

    private static bool IsZeroEconomicComponent(
        GeneratedPostingLineDto line,
        IReadOnlyList<AccountingRuleFormulaDto> formulas,
        IReadOnlyDictionary<string, decimal>? economicComponents)
        => FindEconomicComponentFormula(line.AmountFormulaId, formulas) is { } formula
           && ResolveEconomicComponent(formula.FormulaId, economicComponents) == 0m;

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
            if (FindEconomicComponentFormula(allocation.FormulaId, rule.Formulas) is not null)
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
