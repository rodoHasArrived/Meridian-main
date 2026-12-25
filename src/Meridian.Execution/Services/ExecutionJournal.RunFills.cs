using Meridian.Execution.Sdk;

namespace Meridian.Execution.Services;

/// <summary>
/// One retained fill increment of an order a strategy run placed, with the charges its report
/// stated. A null charge was not reported; it is not a charge of zero.
/// </summary>
/// <param name="ValueFactor">
/// Money per unit of quantity per unit of price: 0.01 for face value quoted as a percentage of par,
/// otherwise the money multiplier the paper book booked (1 for cash equities, and for a record
/// that carries no booked multiplier, which the paper book replays at 1x).
/// </param>
/// <param name="SettlesVariationMargin">The book moved no notional for this fill (futures under daily variation margin).</param>
/// <param name="MultiplierKnown">
/// False when the record carries no booked multiplier but a lot multiplier other than 1 or an option
/// identity: a paper book booked it at 1x, another book may not have, so <paramref name="ValueFactor"/> is not vouched for.
/// </param>
/// <param name="Currency">
/// The settlement currency the journal vouches for: USD when the order was dispatched as a USD US
/// equity, otherwise null (not stated).
/// </param>
/// <param name="AccruedInterestPer100">
/// Bond accrued interest quoted per 100 face on a face-value fill. Whether it changed hands depends on
/// the position the fill met, which the fill alone does not state.
/// </param>
public sealed record JournalRunFill(
    string OrderId, string Symbol, OrderSide Side, decimal Quantity, decimal Price,
    decimal? Commission, decimal? Fees, decimal? SlippageCost, DateTimeOffset FilledAt,
    decimal ValueFactor = 1m, bool SettlesVariationMargin = false, bool MultiplierKnown = true,
    string? Currency = null, decimal? AccruedInterestPer100 = null);

/// <summary>The retained fills of a run's orders; <paramref name="Complete"/> is false when any order's fills fall short of its filled quantity.</summary>
public sealed record JournalRunFills(IReadOnlyList<JournalRunFill> Fills, bool Complete);

public sealed partial class ExecutionJournal
{
    /// <summary>
    /// The retained fill increments of every order <paramref name="runId"/> placed, in time order.
    /// This reads evidence only: it posts nothing and changes no order.
    /// </summary>
    public async Task<JournalRunFills> RunFillsAsync(Guid accountId, string runId, CancellationToken ct = default, string? scope = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var orders = await OrdersAsync(accountId, take: int.MaxValue, ct: ct, scope: scope).ConfigureAwait(false);
        var complete = true;
        var rows = new List<JournalRunFill>();
        foreach (var order in orders.Where(order => string.Equals(order.RunId, runId, StringComparison.Ordinal) && order.FilledQuantity > 0m))
        {
            ct.ThrowIfCancellationRequested();
            var fills = new List<JournalFill>();
            complete &= CollectFills(order, fills);
            var usd = order.Events.FirstOrDefault(entry => entry.Kind == "Dispatch")?.ReportingAssetClass
                == ExecutionReportingAssetClasses.UsdUsEquity;
            foreach (var fill in fills)
            {
                var report = fill.Report;
                // The paper book's own replay rule: a record without a booked multiplier was booked at 1x.
                var faceValue = report.UsesFaceValuePercentageOfPar;
                var factor = faceValue ? 0.01m : report.BookedMoneyMultiplier ?? 1m;
                var known = faceValue || report.BookedMoneyMultiplier.HasValue
                    || report.LotMultiplier is null or 1m && report.OptionContract is null;
                rows.Add(new(order.OrderId, report.Symbol, report.Side, fill.Quantity, fill.Price,
                    report.Commission, report.Fees, report.SlippageCost, report.Timestamp, factor,
                    report.BookedVariationMargin == true, known, usd ? "USD" : null,
                    faceValue ? report.AccruedInterestPer100 : null));
            }
        }
        return new([.. rows.OrderBy(row => row.FilledAt).ThenBy(row => row.OrderId, StringComparer.Ordinal)], complete);
    }
}
