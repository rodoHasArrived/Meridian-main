using Meridian.Contracts.Ledger;
using Meridian.Ledger;

namespace Meridian.FinancialOperations.Ledger;

/// <summary>Resolves configured chart paths and the account classifications accepted by generated posting rules.</summary>
public static class PostingChartAccounts
{
    /// <summary>
    /// Indexes normalized paths for rule review and journal construction. An absent key means
    /// missing. A present key with a null value identifies multiple possible accounts.
    /// </summary>
    public static IReadOnlyDictionary<string, ChartOfAccountsNodeDto?> IndexByPath(IReadOnlyList<ChartOfAccountsNodeDto> chart)
        => chart.Where(static node => !string.IsNullOrWhiteSpace(node.Path))
            .GroupBy(static node => node.Path.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.Count() == 1 ? group.Single() : null,
                StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, LedgerAccountType> SupportedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        [nameof(LedgerAccountType.Asset)] = LedgerAccountType.Asset,
        [nameof(LedgerAccountType.Liability)] = LedgerAccountType.Liability,
        [nameof(LedgerAccountType.Equity)] = LedgerAccountType.Equity,
        [nameof(LedgerAccountType.Revenue)] = LedgerAccountType.Revenue,
        [nameof(LedgerAccountType.Expense)] = LedgerAccountType.Expense
    };

    /// <summary>Accepts one configured classification name, ignoring case and surrounding whitespace.</summary>
    public static bool TryResolveType(string? name, out LedgerAccountType accountType)
        => SupportedNames.TryGetValue(name?.Trim() ?? string.Empty, out accountType);
}
