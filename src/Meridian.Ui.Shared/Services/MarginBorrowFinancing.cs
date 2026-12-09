using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Reads one account's provider-reported securities-borrow rows next to its short positions.
/// </summary>
/// <remarks>
/// This is a reading of the broker's evidence, not a financing calculation: it sums only figures the
/// broker reported, in one currency, and says which rows were missing. It never estimates a rate,
/// accrues interest, posts to the ledger or initiates a buy-in.
/// </remarks>
public static class MarginBorrowFinancing
{
    /// <summary>Calendar days ahead of the snapshot date in which a scheduled recall is shown as upcoming.</summary>
    public const int RecallNoticeDays = 5;

    public static MarginBorrowFinancingDto? Build(
        BrokerageAccountSnapshotDto snapshot,
        IReadOnlyList<StatementCanonicalRecord> positionRecords,
        IReadOnlyList<BrokerageBorrowPositionSnapshotDto> borrowPositions)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(positionRecords);
        ArgumentNullException.ThrowIfNull(borrowPositions);

        var shortSymbols = positionRecords
            .GroupBy(static record => record.Symbol.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Sum(static record => record.Quantity) < 0m)
            .Select(static group => group.Key)
            .ToArray();
        if (borrowPositions.Count == 0 && shortSymbols.Length == 0)
            return null;

        var currencies = borrowPositions
            .Select(static borrow => borrow.Currency?.Trim().ToUpperInvariant() ?? string.Empty)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        string? currency = currencies.Length switch
        {
            0 => null,
            1 when currencies[0].Length > 0 => currencies[0],
            1 => null,
            _ => MarginPositionCurrencies.Mixed
        };
        // A total is only meaningful in one known currency and only when every row reported the figure.
        var summable = currency is not null && currency != MarginPositionCurrencies.Mixed;

        var borrowedSymbols = new HashSet<string>(
            borrowPositions.Select(static borrow => borrow.Symbol.Trim()), StringComparer.OrdinalIgnoreCase);
        var snapshotDate = DateOnly.FromDateTime(snapshot.AsOf.UtcDateTime);
        var flagged = borrowPositions
            .Select(borrow => (Borrow: borrow, Urgency: ClassifyUrgency(borrow, snapshotDate)))
            .Where(static item => item.Urgency is not null)
            .Select(static item => new MarginBorrowRecallDto(
                Symbol: item.Borrow.Symbol.Trim(),
                Quantity: Math.Abs(item.Borrow.Quantity),
                Status: item.Borrow.Status.ToString(),
                RecallDate: item.Borrow.RecallDate,
                Urgency: item.Urgency!))
            .OrderBy(static recall => UrgencyRank(recall.Urgency))
            .ThenBy(static recall => recall.RecallDate ?? DateOnly.MaxValue)
            .ThenBy(static recall => recall.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new MarginBorrowFinancingDto(
            Currency: currency,
            BorrowPositionCount: borrowPositions.Count,
            ReportedDailyBorrowCost: summable && borrowPositions.All(static borrow => borrow.DailyCost.HasValue)
                ? borrowPositions.Sum(static borrow => borrow.DailyCost!.Value)
                : null,
            ReportedBorrowCollateral: summable && borrowPositions.All(static borrow => borrow.Collateral.HasValue)
                ? borrowPositions.Sum(static borrow => borrow.Collateral!.Value)
                : null,
            UnpricedBorrowCount: borrowPositions.Count(static borrow => !borrow.DailyCost.HasValue),
            ShortSymbolsWithoutBorrow: shortSymbols
                .Where(symbol => !borrowedSymbols.Contains(symbol))
                .OrderBy(static symbol => symbol, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            RecallsAndUnavailable: flagged,
            ProviderReportsBorrows: borrowPositions.Count > 0);
    }

    internal static string? ClassifyUrgency(BrokerageBorrowPositionSnapshotDto borrow, DateOnly snapshotDate)
    {
        if (borrow.Status == BrokerageBorrowStatus.Recalled ||
            borrow.RecallDate is { } due && due <= snapshotDate)
        {
            return "Due";
        }

        if (borrow.RecallDate is { } upcoming && upcoming <= snapshotDate.AddDays(RecallNoticeDays))
            return "Upcoming";

        return borrow.Status is BrokerageBorrowStatus.Unavailable or BrokerageBorrowStatus.LocateRequired
            ? "Unavailable"
            : null;
    }

    /// <summary>Operator alerts for the account's borrow state. Severity never triggers an automatic action.</summary>
    public static IEnumerable<MarginControlAlertDto> BuildAlerts(MarginControlAccountDto account)
    {
        if (account.BorrowFinancing is not { } borrow)
            yield break;

        foreach (var recall in borrow.RecallsAndUnavailable ?? [])
        {
            var (severity, code, message) = recall.Urgency switch
            {
                "Due" => ("Critical", "BORROW_RECALLED",
                    recall.RecallDate is { } date
                        ? $"Borrow on {recall.Quantity:N0} {recall.Symbol} is recalled (recall date {date:yyyy-MM-dd})."
                        : $"Borrow on {recall.Quantity:N0} {recall.Symbol} is reported as recalled."),
                "Upcoming" => ("Warning", "BORROW_RECALL_SCHEDULED",
                    $"Borrow on {recall.Quantity:N0} {recall.Symbol} is scheduled for recall on {recall.RecallDate:yyyy-MM-dd}."),
                _ => ("Warning", "BORROW_UNAVAILABLE",
                    $"Borrow on {recall.Quantity:N0} {recall.Symbol} is reported as {recall.Status}.")
            };
            yield return new MarginControlAlertDto(
                severity, account.ProviderId, account.AccountId, code, message,
                "Confirm the borrow with the broker and decide on cover or substitution; Meridian will not buy in automatically.");
        }

        var unborrowed = borrow.ShortSymbolsWithoutBorrow ?? [];
        if (unborrowed.Count > 0)
        {
            yield return borrow.ProviderReportsBorrows
                ? new MarginControlAlertDto(
                    "Warning", account.ProviderId, account.AccountId, "SHORT_WITHOUT_BORROW",
                    $"Short positions with no borrow in the provider's borrow report: {string.Join(", ", unborrowed)}.",
                    "Confirm a locate or borrow exists for each short before adding to it.")
                : new MarginControlAlertDto(
                    "Info", account.ProviderId, account.AccountId, "BORROW_NOT_REPORTED",
                    $"The provider evidence has no borrow section, so borrow for {string.Join(", ", unborrowed)} is unverified.",
                    "Import a statement that includes stock-borrow detail to verify borrow and its cost.");
        }

        if (borrow.BorrowPositionCount > 0 && borrow.ReportedDailyBorrowCost is null)
        {
            var reason = borrow.Currency == MarginPositionCurrencies.Mixed
                ? "the borrow rows are reported in more than one currency"
                : $"{borrow.UnpricedBorrowCount} of {borrow.BorrowPositionCount} borrow rows report no daily cost";
            yield return new MarginControlAlertDto(
                "Info", account.ProviderId, account.AccountId, "BORROW_COST_INCOMPLETE",
                $"Daily borrow cost is not totalled because {reason}.",
                "Treat the carrying cost of these shorts as unknown, not zero, until the broker reports it.");
        }
    }

    private static int UrgencyRank(string urgency) => urgency switch
    {
        "Due" => 0,
        "Upcoming" => 1,
        _ => 2
    };
}
