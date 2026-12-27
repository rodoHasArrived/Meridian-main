using System.Collections.ObjectModel;
using System.Globalization;
using Meridian.Contracts.Ledger;

namespace Meridian.Wpf.ViewModels.Accounting;

/// <summary>One economic component input on the posting-candidate preview. Blank means "not supplied".</summary>
public sealed class EconomicComponentInputRow : BindableBase
{
    private string _value = string.Empty;

    public EconomicComponentInputRow(string componentId, string label, string meaning)
    {
        ComponentId = componentId;
        Label = label;
        Meaning = meaning;
    }

    public string ComponentId { get; }

    public string Label { get; }

    public string Meaning { get; }

    public string Value
    {
        get => _value;
        set => SetProperty(ref _value, value ?? string.Empty);
    }
}

public sealed partial class AccountingConfigureViewModel
{
    /// <summary>
    /// One input per economic component the candidate rule posts (principal, interest, accrued interest,
    /// commission, fee, withholding tax). Empty for rules that do not use components. Matches the browser
    /// Rules Studio dry-run inputs over the same shared contract.
    /// </summary>
    public ObservableCollection<EconomicComponentInputRow> PostingCandidateComponentInputs { get; } = [];

    public bool HasPostingCandidateComponentInputs => PostingCandidateComponentInputs.Count > 0;

    /// <summary>Rebuilds the inputs for the rule the candidate preview will use, keeping values already typed.</summary>
    private void RefreshPostingCandidateComponentInputs()
    {
        var rule = _configuration is null ? null : ResolvePostingCandidateRule(_configuration);
        var fields = EconomicComponentFields(rule);
        var previous = PostingCandidateComponentInputs.ToDictionary(static row => row.ComponentId, static row => row.Value, StringComparer.Ordinal);
        PostingCandidateComponentInputs.Clear();
        foreach (var field in fields)
        {
            PostingCandidateComponentInputs.Add(new EconomicComponentInputRow(field.ComponentId, field.DisplayName, field.Meaning)
            {
                Value = previous.GetValueOrDefault(field.ComponentId) ?? string.Empty
            });
        }

        RaisePropertyChanged(nameof(HasPostingCandidateComponentInputs));
    }

    /// <summary>The components the rule's generated lines post, in vocabulary order.</summary>
    internal static IReadOnlyList<AccountingEconomicComponentDefinitionDto> EconomicComponentFields(PostingRuleDto? rule)
    {
        if (rule is null)
            return [];
        var lineFormulaIds = rule.GeneratedPostings
            .Select(static line => line.AmountFormulaId?.Trim())
            .Where(static id => !string.IsNullOrEmpty(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var referenced = rule.Formulas
            .Where(formula => formula.Kind == AccountingRuleFormulaKindDto.EconomicComponent && lineFormulaIds.Contains(formula.FormulaId?.Trim() ?? string.Empty))
            .Select(static formula => AccountingEconomicComponents.Canonicalize(formula.FormulaId))
            .Where(static id => id is not null)
            .ToHashSet(StringComparer.Ordinal);
        return AccountingEconomicComponents.Definitions.Where(definition => referenced.Contains(definition.ComponentId)).ToArray();
    }

    /// <summary>
    /// Reads the inputs: blank is "not supplied" (the server reports it, never zero); anything else must be
    /// a non-negative invariant decimal. Returns null components when the rule posts none.
    /// </summary>
    internal static bool TryParseEconomicComponentInputs(
        IEnumerable<EconomicComponentInputRow> rows,
        out IReadOnlyDictionary<string, decimal>? components,
        out string? error)
    {
        var parsed = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var any = false;
        foreach (var row in rows)
        {
            any = true;
            var text = row.Value.Trim();
            if (text.Length == 0)
                continue;
            if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) || amount < 0m)
            {
                components = null;
                error = $"Enter a non-negative amount for {row.Label}, or leave it blank to treat it as not supplied.";
                return false;
            }

            parsed[row.ComponentId] = amount;
        }

        components = any ? parsed : null;
        error = null;
        return true;
    }
}
