using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;

namespace Meridian.FinancialOperations.Reconciliation.Financing;

/// <summary>
/// Compares a provider's stated daily borrow cost with the borrow fees it charged for the same
/// symbol. Both sides are the provider's own figures; the check only says whether they agree.
/// </summary>
/// <remarks>
/// A borrow row is a point-in-time snapshot, so it is compared with the single latest fee date for
/// its symbol, and only when that date is close to the snapshot. Comparing it with a period total
/// would mix in days when the position was a different size. Amounts are compared as magnitudes:
/// providers sign fees as cash out and state daily cost as a positive figure.
/// </remarks>
internal sealed class BorrowFeeChecker
{
    // (symbol, currency) -> date -> signed charged fee for that date.
    private readonly Dictionary<(string Symbol, string? Currency), SortedDictionary<DateOnly, decimal>> _fees = new();

    /// <summary>Records one charged borrow-fee event. Events without a symbol cannot be matched and are ignored here.</summary>
    public void AddChargedFee(string? symbol, string? currency, DateOnly date, decimal amount)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return;
        var key = (symbol.Trim().ToUpperInvariant(), currency);
        if (!_fees.TryGetValue(key, out var byDate))
            _fees[key] = byDate = new SortedDictionary<DateOnly, decimal>();
        byDate[date] = byDate.GetValueOrDefault(date) + amount;
    }

    public IReadOnlyList<FinancingBorrowFeeCheckDto> Check(
        IReadOnlyList<BrokerageBorrowPositionSnapshotDto> borrows,
        DateOnly? snapshotDate,
        Func<string?, string?> normalizeCurrency)
    {
        var checks = new List<FinancingBorrowFeeCheckDto>();
        var matchedKeys = new HashSet<(string, string?)>();
        foreach (var borrow in borrows)
        {
            var key = (borrow.Symbol.Trim().ToUpperInvariant(), normalizeCurrency(borrow.Currency));
            matchedKeys.Add(key);
            var dailyCost = borrow.DailyCost is { } cost ? Math.Abs(cost) : (decimal?)null;
            var tolerance = Math.Max(FinancingBorrowFeeCheck.MinimumTolerance,
                (dailyCost ?? 0m) * FinancingBorrowFeeCheck.RelativeTolerance);
            _fees.TryGetValue(key, out var byDate);
            var latest = byDate is { Count: > 0 } ? byDate.Last() : (KeyValuePair<DateOnly, decimal>?)null;
            var latestFee = latest is { } entry ? Math.Abs(entry.Value) : (decimal?)null;

            string status;
            if (dailyCost is null)
                status = "CostNotReported";
            else if (latest is null)
                status = dailyCost.Value == 0m ? "Matched" : "NoFeeCharged";
            else if (snapshotDate is { } asOf && Math.Abs(asOf.DayNumber - latest.Value.Key.DayNumber) > FinancingBorrowFeeCheck.MaximumDateGapDays)
                status = "DatesTooFarApart";
            else
                status = Math.Abs(latestFee!.Value - dailyCost.Value) <= tolerance ? "Matched" : "Differs";

            checks.Add(new FinancingBorrowFeeCheckDto(
                Symbol: borrow.Symbol.Trim(),
                Currency: key.Item2,
                Status: status,
                ReportedDailyCost: dailyCost,
                SnapshotDate: snapshotDate,
                LatestDailyFee: latestFee,
                LatestFeeDate: latest?.Key,
                ChargedFeeDays: byDate?.Count ?? 0,
                Variance: latestFee is { } fee && dailyCost is { } stated ? fee - stated : null,
                Tolerance: tolerance));
        }

        foreach (var (key, byDate) in _fees)
        {
            if (matchedKeys.Contains(key) || byDate.Count == 0)
                continue;
            var latest = byDate.Last();
            checks.Add(new FinancingBorrowFeeCheckDto(
                Symbol: key.Symbol,
                Currency: key.Currency,
                Status: "FeeWithoutBorrow",
                SnapshotDate: snapshotDate,
                LatestDailyFee: Math.Abs(latest.Value),
                LatestFeeDate: latest.Key,
                ChargedFeeDays: byDate.Count,
                Tolerance: FinancingBorrowFeeCheck.MinimumTolerance));
        }

        return checks
            .OrderBy(static check => StatusRank(check.Status))
            .ThenBy(static check => check.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static int StatusRank(string status) => status switch
    {
        "Differs" => 0,
        "NoFeeCharged" => 1,
        "FeeWithoutBorrow" => 2,
        "DatesTooFarApart" => 3,
        "CostNotReported" => 4,
        _ => 5
    };
}
