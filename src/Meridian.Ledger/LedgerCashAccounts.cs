namespace Meridian.Ledger;

/// <summary>
/// Decides which ledger accounts are cash. Posting checks, the cash-flow statement, loan cash,
/// three-way reconciliation and reporting controls share this rule. The few readers that ask a
/// narrower question, such as only the account named <c>Cash</c>, keep their own test.
/// </summary>
/// <remarks>
/// There are two questions, and they have different answers for an account such as
/// <c>Cash Clearing</c>. <see cref="IsCash"/> follows the naming convention a configured chart may
/// extend. <see cref="IsPostingChartCash"/> accepts only the accounts
/// <see cref="LedgerAccounts.CashAccount"/> and <see cref="LedgerAccounts.CashInCurrency"/> create.
/// </remarks>
public static class LedgerCashAccounts
{
    /// <summary>
    /// Whether an account name follows the cash convention: it starts with "Cash", in any case. A
    /// name alone does not make an account cash; <c>Cash Interest Income</c> is revenue.
    /// </summary>
    public static bool HasCashName(string accountName)
    {
        ArgumentNullException.ThrowIfNull(accountName);
        return accountName.StartsWith("Cash", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether this is a cash account: an asset whose name follows the cash convention.</summary>
    public static bool IsCash(LedgerAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.AccountType == LedgerAccountType.Asset && HasCashName(account.Name);
    }

    /// <summary>
    /// Whether this is a cash account of the posting chart: the asset <c>Cash</c>, or a per-currency
    /// <c>Cash (EUR)</c>, spelled exactly.
    /// </summary>
    public static bool IsPostingChartCash(LedgerAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.AccountType == LedgerAccountType.Asset
            && (string.Equals(account.Name, "Cash", StringComparison.Ordinal)
                || (account.Name.StartsWith("Cash (", StringComparison.Ordinal)
                    && account.Name.EndsWith(')')));
    }
}
