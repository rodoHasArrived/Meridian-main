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

    /// <summary>
    /// The posting reference for a configured account. Only a coded account in an active
    /// configuration has one, so a draft or uncoded chart never vouches for a posting.
    /// </summary>
    public static LedgerAccountChartReference? GetPostingReference(
        AccountingConfigurationWorkspaceDto configuration, ChartOfAccountsNodeDto node)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(node);
        return node.AccountCode is { } code && configuration.Status == AccountingConfigurationStatusDto.Active
            ? new LedgerAccountChartReference(node.NodeId, configuration.ConfigurationVersion, code)
            : null;
    }

    /// <summary>
    /// Finds the one unarchived chart account a posting names, honoring an explicit node id when
    /// the line carries one. Returns null when nothing matches or the match is ambiguous.
    /// </summary>
    public static ChartOfAccountsNodeDto? FindByAccount(
        IReadOnlyList<ChartOfAccountsNodeDto> chart, LedgerAccount account, string? nodeId = null)
    {
        ArgumentNullException.ThrowIfNull(chart);
        ArgumentNullException.ThrowIfNull(account);
        var matches = chart.Where(node => !node.IsArchived
                && (nodeId is null || string.Equals(node.NodeId, nodeId, StringComparison.Ordinal))
                // Ledger balances are keyed by the exact name, so a different casing is another account.
                && string.Equals(node.AccountName, account.Name, StringComparison.Ordinal)
                && TryResolveType(node.AccountType, out var type) && type == account.AccountType
                && (string.IsNullOrWhiteSpace(node.Symbol)
                    || string.Equals(node.Symbol.Trim(), account.Symbol, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrWhiteSpace(node.FinancialAccountId)
                    || string.Equals(node.FinancialAccountId.Trim(), account.FinancialAccountId, StringComparison.OrdinalIgnoreCase)))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    /// <summary>
    /// Restores the chart references a retained journal was posted with onto a rebuild of the same
    /// posting. The reference is posting-time evidence: a later chart revision, or a journal posted
    /// before references were attached, must not turn an exact retry into a conflict. A line that
    /// names a different chart account keeps its own reference, so the store still refuses it.
    /// </summary>
    public static JournalEntry WithRetainedReferences(JournalEntry rebuilt, JournalEntry retained)
    {
        ArgumentNullException.ThrowIfNull(rebuilt);
        ArgumentNullException.ThrowIfNull(retained);
        return rebuilt.Lines.Count != retained.Lines.Count
            ? rebuilt
            : WithReferences(rebuilt, (line, index) =>
            {
                var original = retained.Lines[index];
                return LedgerSecurityKeyMigration.IsRetainedEquivalent(line.Account, original.Account)
                    && (line.ChartAccount is null || original.ChartAccount is null
                        || (line.ChartAccount.NodeId == original.ChartAccount.NodeId
                            && line.ChartAccount.AccountCode == original.ChartAccount.AccountCode))
                    ? original.ChartAccount
                    : line.ChartAccount;
            });
    }

    /// <summary>Copies a journal, replacing only each line's chart reference.</summary>
    internal static JournalEntry WithReferences(
        JournalEntry entry, Func<LedgerEntry, int, LedgerAccountChartReference?> reference)
        => new(entry.JournalEntryId, entry.Timestamp, entry.Description,
            entry.Lines.Select((line, index) => new LedgerEntry(line.EntryId, line.JournalEntryId, line.Timestamp,
                line.Account, line.Debit, line.Credit, line.Description, line.Dimensions, line.Currency)
            {
                Memo = line.Memo,
                ChartAccount = reference(line, index)
            }).ToArray(),
            entry.Metadata);
}
