using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Contracts;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Reads the synced brokerage accounts for the supplied, already authorized fund accounts. The
/// brokerage service owns duplicate-link detection and comparison-only status.
/// </summary>
public delegate Task<IReadOnlyList<BrokerageHouseholdAccountDto>> HouseholdBrokerageAccountReader(
    IReadOnlySet<Guid> fundAccountIds, CancellationToken ct);

public sealed partial class FamilyOfficeReadService
{
    private const int StaleAfterDays = 2;

    private static bool IsStale(DateOnly asOfDate, DateOnly today) => asOfDate < today.AddDays(-StaleAfterDays);

    /// <summary>
    /// A sole family office stays the default when individual clients exist beside it.
    /// </summary>
    private static ClientSummaryDto? SelectDefaultClient(IReadOnlyList<ClientSummaryDto> clients)
    {
        if (clients.Count == 1)
            return clients[0];

        var offices = clients.Where(static client => client.ClientSegmentKind == ClientSegmentKind.FamilyOffice).ToArray();
        return offices.Length == 1 ? offices[0] : null;
    }

    private async Task<BrokerageCoverage> ReadBrokerageAccountsAsync(
        IReadOnlyList<AccountSummaryDto> accounts, List<string> warnings, CancellationToken ct)
    {
        if (_brokerageAccounts is null || accounts.Count == 0)
            return BrokerageCoverage.Empty;

        try
        {
            var rows = await _brokerageAccounts(accounts.Select(static account => account.AccountId).ToHashSet(), ct).ConfigureAwait(false);
            var duplicates = rows.Where(static row => row.HasDuplicateLink).Select(static row => row.FundAccountId).ToHashSet();
            if (duplicates.Count > 0)
                warnings.Add($"{duplicates.Count} account(s) may be linked to the same brokerage account; they are left out of household totals until the links are corrected.");
            return new BrokerageCoverage(duplicates,
                rows.Where(static row => row.ComparisonAsOf.HasValue).Select(static row => row.FundAccountId).ToHashSet(), IsChecked: true);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            warnings.Add("Brokerage links could not be read, so duplicate accounts were not checked and may be counted twice.");
            return BrokerageCoverage.Empty with { IsChecked = false };
        }
    }

    private static IReadOnlyList<FamilyAccountCoverageDto> BuildAccountCoverage(
        OrganizationStructureGraphDto graph,
        RelevantFamilyGraph relevant,
        IReadOnlyList<AccountContext> contexts,
        BrokerageCoverage brokerage,
        string baseCurrency,
        DateOnly today,
        List<string> warnings)
    {
        var contextsById = contexts.ToDictionary(static context => context.Account.AccountId);
        var rows = relevant.Accounts
            .Select(account => contextsById.TryGetValue(account.AccountId, out var context)
                ? DescribeAccount(graph, context, brokerage, baseCurrency, today)
                : CoverageRow(graph, account, FamilyAccountCoverageStates.Missing,
                    "Account balances could not be read.", "Restore the fund-account read service."))
            .ToList();

        // An account of another client belongs to that client's view and is not disclosed here.
        var assigned = graph.Clients
            .SelectMany(client => SelectRelevantGraph(graph, client, []).Accounts)
            .Select(static account => account.AccountId)
            .ToHashSet();
        var unassigned = graph.Accounts.Concat(graph.UnlinkedAccounts)
            .Where(account => !assigned.Contains(account.AccountId))
            .OrderBy(static account => account.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (unassigned.Length > 0)
            warnings.Add($"{unassigned.Length} account(s) are not linked to any client and are not included in household totals.");
        rows.AddRange(unassigned.Select(account => CoverageRow(graph, account, FamilyAccountCoverageStates.Unassigned,
            "Not linked to a client portfolio.", "Link the account to a portfolio in entity setup.")));
        return rows;
    }

    private static FamilyAccountCoverageDto DescribeAccount(
        OrganizationStructureGraphDto graph, AccountContext context, BrokerageCoverage brokerage, string baseCurrency, DateOnly today)
    {
        var account = context.Account;
        var summary = context.Summary;
        if (context.LacksBalance)
        {
            if (context.HasDuplicateLink)
                return CoverageRow(graph, account, FamilyAccountCoverageStates.DuplicateLink, DuplicateReason, DuplicateAction);

            return brokerage.Comparisons.Contains(account.AccountId)
                ? CoverageRow(graph, account, FamilyAccountCoverageStates.ComparisonOnly,
                    "Only a read-only comparison is available, and comparisons do not enter totals.",
                    "Record a balance from the account statement.")
                : CoverageRow(graph, account, FamilyAccountCoverageStates.Missing,
                    "No balance has been recorded.", "Sync the account or record a balance.");
        }

        var stale = IsStale(summary.AsOfDate, today);
        var currency = TreasuryCashBasis.NormalizeCurrency(summary.Currency);
        var (state, inTotal, reason, action) = context switch
        {
            { HasDuplicateLink: true } => (FamilyAccountCoverageStates.DuplicateLink, false, DuplicateReason, DuplicateAction),
            _ when currency == TreasuryCashBasis.UnspecifiedCurrency => (FamilyAccountCoverageStates.CurrencyUnknown, false,
                "The balance declares no currency.", "Record a balance with its currency."),
            _ when currency != TreasuryCashBasis.NormalizeCurrency(baseCurrency) => (FamilyAccountCoverageStates.OtherCurrency, false,
                $"Held in {currency}; listed separately and not converted.", null),
            { LacksSecuritiesValue: true } => (FamilyAccountCoverageStates.CashOnly, true,
                "Only cash was reported; the value of any securities is unknown.", "Record a balance that includes securities."),
            _ when stale => (FamilyAccountCoverageStates.Stale, true,
                $"The balance is more than {StaleAfterDays} days old.", "Sync the account or record a newer balance."),
            _ => (FamilyAccountCoverageStates.Included, true, (string?)null, (string?)null)
        };

        return CoverageRow(graph, account, state, reason, action) with
        {
            Currency = summary.Currency,
            IsInTotal = inTotal,
            IsStale = stale,
            SourceSystem = summary.SourceSystem,
            AsOfDate = summary.AsOfDate,
            ReconciliationStatus = summary.ReconciliationStatus
        };
    }

    private const string DuplicateReason = "Another account may be linked to the same brokerage account.";
    private const string DuplicateAction = "Correct the brokerage links so each account is linked once.";

    /// <summary>A row outside the total with no balance; callers with a balance fill in its details.</summary>
    private static FamilyAccountCoverageDto CoverageRow(
        OrganizationStructureGraphDto graph, AccountSummaryDto account, string state, string? reason, string? action)
    {
        var ownerId = account.EntityId ?? account.FundId;
        var ownerName = graph.Entities.FirstOrDefault(entity => entity.EntityId == ownerId)?.Name
            ?? graph.Funds.FirstOrDefault(fund => fund.FundId == ownerId)?.Name;
        return new FamilyAccountCoverageDto(
            AccountId: account.AccountId.ToString("D"),
            DisplayName: account.DisplayName,
            OwnerEntityId: ownerId?.ToString("D"),
            OwnerName: ownerName,
            Custodian: account.Institution,
            Currency: account.BaseCurrency,
            State: state,
            IsInTotal: false,
            IsStale: false,
            SourceSystem: null,
            AsOfDate: null,
            ReconciliationStatus: "NotReconciled",
            Reason: reason,
            NextAction: action);
    }

    private sealed record BrokerageCoverage(IReadOnlySet<Guid> Duplicates, IReadOnlySet<Guid> Comparisons, bool IsChecked)
    {
        public static BrokerageCoverage Empty { get; } = new(new HashSet<Guid>(), new HashSet<Guid>(), IsChecked: true);
    }
}
