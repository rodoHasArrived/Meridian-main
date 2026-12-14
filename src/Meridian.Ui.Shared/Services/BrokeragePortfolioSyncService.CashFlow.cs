using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;

namespace Meridian.Ui.Shared.Services;

public sealed partial class BrokeragePortfolioSyncService
{
    public async Task<BrokerageCashFlowSummaryDto> GetCashFlowAsync(
        Guid fundAccountId,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var projection = await LoadProjectionAsync(fundAccountId, ct).ConfigureAwait(false);
        var warnings = new List<string>();
        if (projection is null)
            warnings.Add("No current brokerage sync projection exists for this fund account.");

        var (entries, usable) = await ReadCashEntriesAsync(projection, from, to, warnings, ct).ConfigureAwait(false);
        var totals = entries
            .GroupBy(static entry => CashCurrency(entry.Currency), StringComparer.Ordinal)
            .Where(static group => group.Key is not null)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .Select(static group => new BrokerageCashFlowCurrencyTotalDto(
                Currency: group.Key!,
                TotalInflows: group.Where(static entry => entry.Amount > 0m).Sum(static entry => entry.Amount),
                TotalOutflows: -group.Where(static entry => entry.Amount < 0m).Sum(static entry => entry.Amount),
                NetCashFlow: group.Sum(static entry => entry.Amount),
                TransactionCount: group.Count(),
                ExternalCapital: group.Where(PerformanceReturnFigures.IsExternalCapital).Sum(static entry => entry.Amount),
                OtherActivity: group.Where(static entry => !PerformanceReturnFigures.IsExternalCapital(entry)
                    && entry.Category != PerformanceReturnFigures.UnclassifiedCategory).Sum(static entry => entry.Amount),
                Unclassified: group.Where(static entry => entry.Category == PerformanceReturnFigures.UnclassifiedCategory)
                    .Sum(static entry => entry.Amount)))
            .ToArray();

        var unknown = entries.Length - totals.Sum(static total => total.TransactionCount);
        if (unknown > 0)
            warnings.Add($"{unknown} cash transaction(s) have missing or unrecognized currency and are excluded from totals.");
        if (totals.Length > 1)
            warnings.Add("Cash transactions span multiple currencies. No FX conversion or combined total is available.");
        if (entries.Any(static entry => entry.Category == PerformanceReturnFigures.UnclassifiedCategory))
            warnings.Add("Unclassified activity is included in net cash. Review its treatment before measuring returns.");

        // A single foreign-currency flow retains its own currency even if the account reports in another.
        var single = usable && unknown == 0 && totals.Length == 1 ? totals[0] : null;
        return new BrokerageCashFlowSummaryDto(
            FundAccountId: fundAccountId,
            ProviderId: projection?.Link.ProviderId,
            ExternalAccountId: projection?.Link.ExternalAccountId,
            AccountKind: projection?.Link.AccountKind ?? BrokerageAccountKindDto.Unknown,
            From: from,
            To: to,
            TotalInflows: single?.TotalInflows,
            TotalOutflows: single?.TotalOutflows,
            NetCashFlow: single?.NetCashFlow,
            Currency: single?.Currency,
            TransactionCount: entries.Length,
            Entries: entries,
            Warnings: warnings,
            CurrencyTotals: totals,
            SyncedAt: projection?.SyncedAt)
        { LinkId = projection?.Link.LinkId };
    }

    // The provider can report one transaction in both its cash list and its typed activity list.
    // Enrich the cash row once. Never append a second flow or infer capital from a conflicting row.
    private static FundAccountBrokerageCashTransactionDto[] MapCashTransactions(BrokerageActivitySnapshotDto? activity)
    {
        if (activity is null)
            return [];

        var events = (activity.Activities ?? []).ToLookup(static row => row.EventId, StringComparer.Ordinal);
        return activity.CashTransactions.Select(cash => new FundAccountBrokerageCashTransactionDto(
            cash.TransactionId, cash.TransactionType, cash.Amount, cash.Currency, cash.PostedAt, cash.Symbol, cash.Description)
        {
            CanonicalCategory = TypedCashCategory(activity.AccountId, cash, events[cash.TransactionId])
        }).ToArray();
    }

    private static string? TypedCashCategory(
        string accountId,
        BrokerageCashTransactionDto cash,
        IEnumerable<BrokerageActivityEventDto> events)
    {
        var matches = events.Take(2).ToArray();
        if (matches.Length == 0)
            return null;

        var activity = matches[0];
        if (matches.Length != 1 || activity.NetAmount != cash.Amount || activity.EffectiveAt != cash.PostedAt
            || CashCurrency(cash.Currency) is not { } currency || CashCurrency(activity.Currency) != currency
            || (activity.Metadata?.TryGetValue(BrokerageActivityMetadataKeys.AccountId, out var owner) == true && owner != accountId)
            || !string.Equals(activity.Symbol, cash.Symbol, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(activity.ProviderCode?.Trim(), cash.TransactionType?.Trim(), StringComparison.OrdinalIgnoreCase))
            return PerformanceReturnFigures.UnclassifiedCategory;

        return activity.Subtype switch
        {
            BrokerageActivitySubtype.CashDeposit => "Deposit",
            BrokerageActivitySubtype.CashWithdrawal => "Withdrawal",
            BrokerageActivitySubtype.CashTransfer or BrokerageActivitySubtype.AcatsCash => "Transfer",
            BrokerageActivitySubtype.CashDividend => "Dividend",
            BrokerageActivitySubtype.CreditInterest or BrokerageActivitySubtype.MarginInterest => "Interest",
            BrokerageActivitySubtype.Fee or BrokerageActivitySubtype.CryptoFee or BrokerageActivitySubtype.BorrowFee => "Fee",
            _ => PerformanceReturnFigures.UnclassifiedCategory
        };
    }

    private static string? CashCurrency(string? currency)
    {
        var code = currency?.Trim().ToUpperInvariant();
        return Iso4217Currencies.IsRecognized(code) ? code : null;
    }

    // A current fetch can be incremental. Only use the retained activity projection for this same
    // link and sync. Its provider transaction IDs were already deduplicated before persistence.
    private async Task<(BrokerageCashFlowEntryDto[] Entries, bool Usable)> ReadCashEntriesAsync(
        FundAccountBrokerageSyncActivityDto? projection,
        DateOnly? from,
        DateOnly? to,
        List<string> warnings,
        CancellationToken ct)
    {
        if (projection is null)
            return ([], false);

        var history = await LoadActivityHistoryForActiveLinkAsync(projection.FundAccountId, ct).ConfigureAwait(false);
        var usable = true;
        if (projection.Status.CashTransactionsSupported == false)
        {
            warnings.Add("This activity source does not supply cash transactions. A cash-capable source is required for performance.");
            usable = false;
        }
        else if (projection.Status.ActivityReceived == false || projection.Status.ActivityComplete == false
            || projection.Status.Health == WorkstationBrokerageSyncHealth.Failed)
        {
            warnings.Add("The latest activity fetch failed or was incomplete. Only observed cash is shown. Retry the sync.");
            usable = false;
        }
        else if (projection.Status.ActivityComplete is null)
        {
            warnings.Add("The provider did not confirm activity coverage. Figures use only retained observations.");
        }

        if (history is not null && HistoryMatches(history, projection.Link) && history.UpdatedAt == projection.SyncedAt)
        {
            projection = projection with { CashTransactions = history.CashTransactions };
        }
        else if (usable)
        {
            warnings.Add("Retained activity history is unavailable for this sync. Only the latest snapshot is shown. Retry the sync.");
            usable = false;
        }

        ct.ThrowIfCancellationRequested();
        var entries = FilterCashTransactions(projection, from, to)
            .Select(ToCashFlowEntry)
            .OrderByDescending(static entry => entry.PostedAt)
            .ThenBy(static entry => entry.TransactionId, StringComparer.Ordinal)
            .ToArray();
        return (entries, usable);
    }
}
