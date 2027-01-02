using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;

namespace Meridian.Ui.Shared.Services;

// Brokerage performance read: the existing cash-adjusted figure plus W10-PERF-001 return figures
// from the shared kernel. Split from BrokeragePortfolioSyncService.cs to keep that file under the
// no-new-god-file cap.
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

        var (entries, coverage, _) = await ReadCashEntriesAsync(projection, from, to, warnings, ct).ConfigureAwait(false);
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
        // Legacy open-ended summaries are observations. An explicitly bounded total requires proof.
        var usable = coverage.Status == "Covered" || ((from is null || to is null)
            && coverage.Status is "NoWindow" or "Unverified");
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
        { LinkId = projection?.Link.LinkId, Coverage = coverage };
    }

    private static BrokerageCashFlowEntryDto ToCashFlowEntry(FundAccountBrokerageCashTransactionDto transaction)
        => new(
            TransactionId: transaction.TransactionId,
            TransactionType: transaction.TransactionType,
            Category: transaction.CanonicalCategory ?? CategorizeCashTransaction(transaction.TransactionType, transaction.Description),
            Amount: transaction.Amount,
            Currency: transaction.Currency,
            PostedAt: transaction.PostedAt,
            Symbol: transaction.Symbol,
            Description: transaction.Description)
        {
            CategoryInferredFromText = transaction.CanonicalCategory is null,
            IsFinancingCharge = transaction.IsFinancingCharge
        };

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
            CanonicalCategory = TypedCashCategory(activity.AccountId, cash, events[cash.TransactionId], out var financing),
            IsFinancingCharge = financing
        }).ToArray();
    }

    private static string? TypedCashCategory(
        string accountId,
        BrokerageCashTransactionDto cash,
        IEnumerable<BrokerageActivityEventDto> events,
        out bool financing)
    {
        financing = false;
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

        financing = cash.Amount < 0m && activity.Subtype is BrokerageActivitySubtype.BorrowFee or BrokerageActivitySubtype.MarginInterest;
        return activity.Subtype switch
        {
            // Settlement of a purchase or sale is an exchange, not capital, income or a cost.
            BrokerageActivitySubtype.TradeFill => "Trade",
            BrokerageActivitySubtype.CashDeposit => "Deposit",
            BrokerageActivitySubtype.CashWithdrawal => "Withdrawal",
            BrokerageActivitySubtype.CashTransfer or BrokerageActivitySubtype.AcatsCash => "Transfer",
            BrokerageActivitySubtype.CashDividend => "Dividend",
            BrokerageActivitySubtype.CapitalGainDistribution => CapitalGainCategory,
            BrokerageActivitySubtype.ReturnOfCapital => ReturnOfCapitalCategory,
            BrokerageActivitySubtype.DividendWithholding or BrokerageActivitySubtype.TaxWithholding => WithholdingTaxCategory,
            BrokerageActivitySubtype.Merger => MergerCashCategory,
            _ when IsHoldingTransfer(activity.Subtype) => HoldingTransferCategory,
            BrokerageActivitySubtype.CreditInterest or BrokerageActivitySubtype.MarginInterest => "Interest",
            BrokerageActivitySubtype.Fee or BrokerageActivitySubtype.CryptoFee or BrokerageActivitySubtype.BorrowFee => "Fee",
            _ => PerformanceReturnFigures.UnclassifiedCategory
        };
    }

    // What the broker identified, by name. None of these is a dividend, interest, a fee or a deposit.
    internal const string CapitalGainCategory = "Capital Gain Distribution";
    internal const string ReturnOfCapitalCategory = "Return of Capital";
    internal const string WithholdingTaxCategory = "Withholding Tax";
    internal const string MergerCashCategory = "Merger Cash";
    internal const string HoldingTransferCategory = "Transfer of Holdings";

    internal static bool IsNamedCategory(string category) => category is CapitalGainCategory or ReturnOfCapitalCategory
        or WithholdingTaxCategory or MergerCashCategory or HoldingTransferCategory;

    // For rows with no typed event. Most of these types contain "DIV", so they are read before the text
    // match that would call them dividend income. The free-text description is not evidence enough: an
    // interest payment can mention the tax withheld from it.
    private static string? NamedDistribution(string? transactionType)
    {
        var type = transactionType?.Trim().ToUpperInvariant() ?? string.Empty;
        switch (type)
        {
            case "DIVCGL" or "DIVCGS":
                return CapitalGainCategory;
            case "DIVROC":
                return ReturnOfCapitalCategory;
            case "DIVNRA" or "DIVTW" or "DIVTXEX":
                return WithholdingTaxCategory;
        }

        return type.Contains("WITHHOLDING", StringComparison.Ordinal) ? WithholdingTaxCategory
            : type.Contains("RETURN OF CAPITAL", StringComparison.Ordinal) ? ReturnOfCapitalCategory
            : type.Contains("CAPITAL GAIN", StringComparison.Ordinal) ? CapitalGainCategory
            : null;
    }

    private static string? CashCurrency(string? currency)
    {
        var code = ProviderCurrencyCodes.Canonicalize(currency);
        return Iso4217Currencies.IsRecognized(code) ? code : null;
    }

    // Hash the accepted inbox projection, not the current page. A stale history file, a truncated
    // list of rows or a widened interval cannot establish a return, even for two syncs at one instant.
    private static string CashHistoryChecksum(IReadOnlyList<FundAccountBrokerageCashTransactionDto> cash,
        IReadOnlyList<BrokerageActivityCoverageDto> intervals, IReadOnlyList<RetainedHoldingTransfer>? transfers)
    {
        var rows = cash.OrderBy(static row => row.TransactionId, StringComparer.Ordinal);
        // A history written before transfers of holdings were retained keeps its original checksum.
        return Sha256Digest.ComputeUtf8(transfers is null
            ? JsonSerializer.Serialize(new { Rows = rows, Intervals = intervals }, JsonOptions)
            : JsonSerializer.Serialize(new { Rows = rows, Intervals = intervals, HoldingTransfers = transfers }, JsonOptions));
    }

    private async Task<(BrokerageCashFlowEntryDto[] Entries, BrokerageActivityCoverageReportDto Coverage,
        IReadOnlyList<RetainedHoldingTransfer>? HoldingTransfers)> ReadCashEntriesAsync(
        FundAccountBrokerageSyncActivityDto? projection,
        DateOnly? from,
        DateOnly? to,
        List<string> warnings,
        CancellationToken ct)
    {
        var history = projection is null ? null
            : await LoadActivityHistoryForActiveLinkAsync(projection.FundAccountId, ct).ConfigureAwait(false);
        if (history is not null && (projection is null || !HistoryMatches(history, projection.Link)
            || history.UpdatedAt != projection.SyncedAt))
            history = null;
        var intervals = history?.CoveredIntervals ?? [];
        var status = projection?.Status;
        string? reason = null;
        if (status?.CashTransactionsSupported == false)
        {
            reason = "Unsupported";
            warnings.Add("This activity source does not supply cash transactions. A cash-capable source is required for performance.");
        }
        else if (status is null || status.ActivityReceived == false || status.ActivityComplete == false
            || status.Health == WorkstationBrokerageSyncHealth.Failed)
        {
            reason = "Incomplete";
            warnings.Add("The latest activity fetch failed or was incomplete. Only observed cash is shown. Retry the sync.");
        }
        else if (history is null)
        {
            reason = "Incomplete";
            warnings.Add("Retained activity history is unavailable for this sync. Only the latest snapshot is shown. Retry the sync.");
        }
        else if (status.ActivityComplete != true || status.CashTransactionsSupported != true)
        {
            reason = "Unverified";
            warnings.Add("The provider did not confirm complete cash activity. Figures use only retained observations.");
        }

        if (history is not null && projection is not null)
        {
            if ((intervals.Count > 0 || projection.CashHistoryChecksum is not null)
                && (intervals.Count == 0 || CashHistoryChecksum(history.CashTransactions, intervals, history.HoldingTransfers) != projection.CashHistoryChecksum))
            {
                reason = "Incomplete";
                intervals = [];
                warnings.Add("Cash history does not match its sync evidence. Only the latest snapshot is shown. Rescan the affected period.");
            }
            else
            {
                projection = projection with { CashTransactions = history.CashTransactions };
            }
        }

        if (intervals.Count > 0 && SameProvider(projection?.Link.ProviderId, "alpaca"))
            warnings.Add("Alpaca filters by creation time. Cash uses the broker activity date, which may reflect settlement. Figures are provisional and may miss late postings.");
        ct.ThrowIfCancellationRequested();
        var entries = FilterCashTransactions(projection, from, to)
            .Select(ToCashFlowEntry)
            .OrderByDescending(static entry => entry.PostedAt)
            .ThenBy(static entry => entry.TransactionId, StringComparer.Ordinal)
            .ToArray();
        return (entries, DescribeCoverage(intervals, from, to, reason, warnings), history?.HoldingTransfers);
    }

    // UTC calendar dates are inclusive in these endpoints. A read through part of the closing
    // day cannot establish the whole day. No event timestamp or watermark expands a read window.
    private static BrokerageActivityCoverageReportDto DescribeCoverage(
        IReadOnlyList<BrokerageActivityCoverageDto> intervals, DateOnly? from, DateOnly? to,
        string? reason, List<string> warnings)
    {
        if (from > to || to == DateOnly.MaxValue)
        {
            warnings.Add("Select a valid UTC date range with a representable following day.");
            return new("Incomplete", null, null, [], []);
        }

        static DateTimeOffset? Midnight(DateOnly? date) => date.HasValue
            ? new DateTimeOffset(date.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null;
        var start = Midnight(from);
        var end = Midnight(to?.AddDays(1));
        var cursor = start;
        var covered = new List<BrokerageActivityIntervalDto>();
        var missing = new List<BrokerageActivityIntervalDto>();
        foreach (var interval in intervals)
        {
            if (interval.UntilExclusive <= start || interval.FromInclusive >= end)
                continue;
            var left = interval.FromInclusive < start ? start!.Value : interval.FromInclusive;
            var right = interval.UntilExclusive > end ? end!.Value : interval.UntilExclusive;
            if (cursor < left)
                missing.Add(new(cursor!.Value, left));
            covered.Add(new(left, right));
            cursor = right;
        }
        if (cursor < end)
            missing.Add(new(cursor!.Value, end!.Value));

        var result = reason ?? (intervals.Count == 0 ? "Unverified"
            : missing.Count > 0 ? "Gaps"
            : start is null || end is null ? "NoWindow" : "Covered");
        if (result == "Unverified" && reason is null)
            warnings.Add("No bounded cash activity reads are verified. Rescan from the opening date with a supported provider.");
        if (result == "Gaps")
            warnings.Add("The activity read has gaps. Rescan from the first missing time or select fully covered UTC days.");
        if (start is null || end is null)
            warnings.Add("Open-ended cash totals describe observed rows only. Select both dates to assess a full period.");
        return new(result, start, end, covered, missing);
    }

    private static decimal ReturnEquity(AccountBalanceSnapshotDto snapshot)
        => snapshot.CashBalance + (snapshot.SecuritiesMarketValue ?? 0m)
            + (HasDisjointBalanceComponents(snapshot.Source) || StatementBalanceSource.IsStatement(snapshot.Source) ? snapshot.AccruedInterest ?? 0m : 0m);

    public async Task<BrokeragePortfolioPerformanceDto> GetPerformanceAsync(
        Guid fundAccountId,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
        => (await ReadPerformanceAsync(fundAccountId, from, to, ct).ConfigureAwait(false)).Performance;

    /// <summary>The figure with the rows it was measured from, so a bridge explains the same evidence.</summary>
    private async Task<(BrokeragePortfolioPerformanceDto Performance, BrokerageCashFlowEntryDto[] Entries,
        IReadOnlyList<AccountBalanceSnapshotDto> Timeline, string? HoldingsTransferred, bool ValidBalances)> ReadPerformanceAsync(
        Guid fundAccountId,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct,
        bool closingBalances = false)
    {
        ct.ThrowIfCancellationRequested();

        var projection = await LoadProjectionAsync(fundAccountId, ct).ConfigureAwait(false);
        var timeline = await GetBalanceHistoryAsync(fundAccountId, from, to, ct).ConfigureAwait(false);
        if (closingBalances)
            timeline = ClosingBalances(timeline);
        var warnings = new List<string>();
        if (projection is null && timeline.Count == 0)
            warnings.Add("No current brokerage sync projection exists for this fund account.");
        if (timeline.Count < 2)
            warnings.Add("At least two balance snapshots are required for cash-adjusted performance.");

        // An unbounded request must not subtract every historical deposit from the change between
        // two recent valuations. Keep the existing inclusive cash-adjusted convention inside the
        // actual snapshot window. The shared return kernel applies its own external-flow rules.
        var (cashEntries, coverage, holdingTransfers) = await ReadCashEntriesAsync(
            projection,
            timeline.Count == 0 ? from : timeline.Min(static point => point.AsOfDate),
            timeline.Count == 0 ? to : timeline.Max(static point => point.AsOfDate),
            warnings, ct).ConfigureAwait(false);

        var currency = CashCurrency(timeline.FirstOrDefault()?.Currency);
        var blocked = false;
        if (timeline.GroupBy(static point => point.AsOfDate).Any(static day => day.Count() > 1))
        {
            warnings.Add("Multiple valuations share a UTC date. Select a window with one balance snapshot per day.");
            blocked = true;
        }
        string? holdingsTransferred = null;
        if ((closingBalances || coverage.Status == "Covered") && timeline.Count > 1)
        {
            (holdingsTransferred, var notRuledOut) = DescribeHoldingTransfers(holdingTransfers,
                timeline.Min(static point => point.AsOfDate), timeline.Max(static point => point.AsOfDate));
            warnings.AddRange(new[] { holdingsTransferred, notRuledOut }.OfType<string>());
        }
        if (cashEntries.Any(static row => row.Category == PerformanceReturnFigures.UnclassifiedCategory))
            warnings.Add("Unclassified cash is included in the all-cash change. Review it before interpreting any return.");
        if (timeline.Count > 0 && (from > to || to == DateOnly.MaxValue
            || (from.HasValue && from != timeline.Min(static point => point.AsOfDate))
            || (to.HasValue && to != timeline.Max(static point => point.AsOfDate))))
        {
            warnings.Add("The requested endpoints need matching balance snapshots. Select dates with recorded balances.");
            blocked = true;
        }
        if (projection is null && (File.Exists(BuildProjectionPath(fundAccountId)) || File.Exists(BuildCursorPath(fundAccountId))
            || timeline.Any(row => HasDisjointBalanceComponents(row.Source))))
        {
            warnings.Add("A prior sync exists but current brokerage evidence is unavailable. Sync the active link before measuring performance.");
            blocked = true;
        }
        if (projection is not null && (projection.Status.PortfolioReceived == false
            || projection.Balance is not { Cash: not null, Equity: not null }))
        {
            warnings.Add("The latest sync did not supply both cash and equity. Refresh the portfolio before measuring performance.");
            blocked = true;
        }
        if (await HasUnscopedBrokerBalancesAsync(fundAccountId, timeline, ct).ConfigureAwait(false))
        {
            warnings.Add("Balance history cannot be attributed to the current brokerage link. Select a narrower period.");
            blocked = true;
        }
        if (timeline.Count > 0 && (currency is null
            || timeline.Any(point => CashCurrency(point.Currency) != currency)
            || cashEntries.Any(entry => CashCurrency(entry.Currency) != currency)
            || (projection?.Balance is { } balance && CashCurrency(balance.Currency) != currency)))
        {
            warnings.Add("Performance requires one recognized currency across balances and cash activity. Review cash flow by currency.");
            blocked = true;
        }

        if (blocked || currency is null || coverage.Status != "Covered")
        {
            return (new BrokeragePortfolioPerformanceDto(
                fundAccountId, projection?.Link.ProviderId, projection?.Link.ExternalAccountId,
                projection?.Link.AccountKind ?? BrokerageAccountKindDto.Unknown, from, to,
                HasSufficientHistory: false, BeginningEquity: null, EndingEquity: null, NetCashFlow: null,
                CashAdjustedReturn: null, CashAdjustedReturnPercent: null, Points: [], Warnings: warnings,
                ReturnFigures: [], SyncedAt: projection?.SyncedAt)
            { LinkId = projection?.Link.LinkId, Coverage = coverage }, cashEntries, timeline, holdingsTransferred, !blocked && currency is not null);
        }

        var cashByDate = cashEntries
            .GroupBy(static entry => DateOnly.FromDateTime(entry.PostedAt.UtcDateTime))
            .ToDictionary(static group => group.Key, static group => group.Sum(entry => entry.Amount));

        var points = timeline
            .OrderBy(static snapshot => snapshot.AsOfDate)
            .Select(snapshot => new BrokeragePortfolioPerformancePointDto(
                snapshot.AsOfDate,
                ReturnEquity(snapshot),
                snapshot.CashBalance,
                cashByDate.GetValueOrDefault(snapshot.AsOfDate),
                currency))
            .ToArray();

        var beginningEquity = points.Length >= 2 ? points[0].Equity : (decimal?)null;
        var endingEquity = points.Length >= 2 ? points[^1].Equity : (decimal?)null;
        var netCashFlow = cashEntries.Sum(static entry => entry.Amount);
        var cashAdjustedReturn = beginningEquity.HasValue && endingEquity.HasValue
            ? endingEquity.Value - beginningEquity.Value - netCashFlow
            : (decimal?)null;
        // A percentage of negative opening equity has the opposite sign of the gain it describes.
        var cashAdjustedReturnPercent = cashAdjustedReturn.HasValue && beginningEquity.GetValueOrDefault() > 0m
            ? cashAdjustedReturn.Value / beginningEquity!.Value
            : (decimal?)null;

        return (new BrokeragePortfolioPerformanceDto(
            FundAccountId: fundAccountId,
            ProviderId: projection?.Link.ProviderId,
            ExternalAccountId: projection?.Link.ExternalAccountId,
            AccountKind: projection?.Link.AccountKind ?? BrokerageAccountKindDto.Unknown,
            From: from,
            To: to,
            HasSufficientHistory: points.Length >= 2,
            BeginningEquity: beginningEquity,
            EndingEquity: endingEquity,
            NetCashFlow: netCashFlow,
            CashAdjustedReturn: cashAdjustedReturn,
            CashAdjustedReturnPercent: cashAdjustedReturnPercent,
            Points: points,
            Warnings: warnings,
            ReturnFigures: PerformanceReturnFigures.MeasureBrokerage(
                points.Select(point => (point.Date, point.Equity, currency)),
                cashEntries.Select(entry => entry with { Currency = currency }),
                currency,
                holdingsTransferred),
            Currency: currency,
            SyncedAt: projection?.SyncedAt)
        { LinkId = projection?.Link.LinkId, Coverage = coverage }, cashEntries, timeline, holdingsTransferred, !blocked && currency is not null);
    }
}
