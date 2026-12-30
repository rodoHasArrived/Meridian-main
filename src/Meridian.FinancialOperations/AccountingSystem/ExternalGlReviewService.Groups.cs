using Meridian.Contracts.AccountingSystem;
using Meridian.Ledger;

namespace Meridian.FinancialOperations.AccountingSystem;

public sealed partial class ExternalGlReviewService
{
    private static LedgerAccountType GroupType(string type) => type.Trim().ToLowerInvariant() switch
    {
        "asset" or "bank" => LedgerAccountType.Asset,
        "liability" => LedgerAccountType.Liability,
        "equity" => LedgerAccountType.Equity,
        "income" or "revenue" or "other income" => LedgerAccountType.Revenue,
        "expense" or "expenses" => LedgerAccountType.Expense,
        _ => throw new ArgumentException("The external account has no supported reconciliation classification.")
    };

    private static ExternalGlReconciliationGroupDto[]? NormalizeGroups(
        IReadOnlyList<ExternalGlGroupRequestDto>? requests, SortedDictionary<string, string> rules,
        AccountingSystemImportDetailDto chart)
    {
        var purposes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var request in requests ?? [])
        {
            ArgumentNullException.ThrowIfNull(request);
            if (!purposes.TryAdd(Text(request.ExternalAccountId, "group target"), Text(request.ReportingPurpose, "reporting purpose")))
                throw new ArgumentException("Specify one reporting purpose per group.");
        }

        var targets = chart.ChartAccounts.ToDictionary(a => a.ExternalAccountId, StringComparer.Ordinal);
        var result = new List<ExternalGlReconciliationGroupDto>();
        foreach (var members in rules.GroupBy(r => r.Value).Where(g => g.Count() > 1))
        {
            if (!purposes.Remove(members.Key, out var purpose))
                throw new ArgumentException("Every shared target requires an explicit reconciliation group and reporting purpose.");
            var target = targets[members.Key];
            if (string.IsNullOrWhiteSpace(target.AccountType) || string.IsNullOrWhiteSpace(target.Currency))
                throw new ArgumentException("Groups require a classified account and unambiguous book currency.");
            result.Add(new(members.Key, purpose, target.AccountType, GroupType(target.AccountType).ToString(),
                "Debit less credit", target.Currency + " only, no conversion", members.Select(m => m.Key).ToArray()));
        }
        if (purposes.Count > 0)
            throw new ArgumentException("Each reconciliation group needs at least two mapped accounts.");
        return result.Count == 0 ? null : result.ToArray();
    }

    private sealed class Contributions(ExternalGlReconciliationGroupDto definition)
    {
        private readonly Dictionary<string, ExternalGlBalanceBridgeDto> balances = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, LedgerAccount> identities = new(StringComparer.OrdinalIgnoreCase);

        internal void Add(Account row, LedgerAccount account, bool opening, decimal debit, decimal credit)
        {
            if (account.AccountType.ToString() != definition.MeridianAccountType)
                row.Issues.Add("IncompatibleMemberClassification");
            if (!identities.TryAdd(account.Name, account) && identities[account.Name] != account)
                row.Issues.Add("AmbiguousMemberIdentity");
            var prior = balances.GetValueOrDefault(account.Name) ?? new ExternalGlBalanceBridgeDto(0m, 0m, 0m, 0m);
            balances[account.Name] = new(prior.Opening + (opening ? debit - credit : 0m),
                prior.Debit + (opening ? 0m : debit), prior.Credit + (opening ? 0m : credit),
                prior.Closing + debit - credit);
        }

        internal ExternalGlGroupResultDto Finish(Account row)
        {
            var parts = definition.Members.Select(name => new ExternalGlContributionDto(name, balances.GetValueOrDefault(name))).ToArray();
            if (parts.Any(p => p.Balance is null))
                row.Issues.Add("MissingRequiredMember");
            if (parts.Count(p => p.Balance != null) != balances.Count)
                row.Issues.Add("UnexpectedGroupMember");
            return new(definition, parts);
        }
    }
}
