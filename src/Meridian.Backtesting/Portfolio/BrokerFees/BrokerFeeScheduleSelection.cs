using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.Portfolio.BrokerFees;

/// <summary>
/// Resolves the broker fee schedule a <see cref="BacktestRequest"/> selects and decides, before any
/// data is read, whether the native engine can apply it faithfully.
/// </summary>
/// <remarks>
/// The native engine's commission seam carries only symbol, quantity and price, so a schedule is
/// applied as a US cash-equity schedule in USD (<see cref="BrokerFeeScheduleCommissionModel"/>).
/// Every refusal here is explicit: an unknown schedule, a version other than the one the catalog
/// carries, a schedule that cannot price US equities, and instruments that are not shares never
/// fall back to another commission model.
/// </remarks>
public static class BrokerFeeScheduleSelection
{
    /// <summary>Market the native engine prices broker schedules for.</summary>
    public const string NativeMarket = "usa";

    /// <summary>Account currency the native engine prices broker schedules in.</summary>
    public const string NativeCurrency = "USD";

    /// <summary>
    /// The schedule a request selects, or <c>null</c> when it uses another commission kind.
    /// Throws <see cref="InvalidOperationException"/> when the selection cannot be honoured.
    /// </summary>
    public static IBrokerFeeSchedule? Resolve(BacktestRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var problems = request.ValidateCommissionSchedule();
        if (problems.Count > 0)
            throw new InvalidOperationException($"Broker fee schedule selection is invalid: {string.Join(" ", problems)}");
        if (request.CommissionKind != BacktestCommissionKind.BrokerSchedule)
            return null;

        var schedule = BrokerFeeScheduleCatalog.Find(request.CommissionScheduleId!)
            ?? throw new InvalidOperationException(
                $"Unknown broker fee schedule '{request.CommissionScheduleId}'. Known: {string.Join(", ", BrokerFeeScheduleCatalog.All.Select(static s => s.Id))}.");
        if (!string.Equals(schedule.Id, request.CommissionScheduleId, StringComparison.Ordinal))
        {
            // One spelling per schedule keeps one run identity per schedule.
            throw new InvalidOperationException(
                $"Broker fee schedule '{request.CommissionScheduleId}' must be named exactly as '{schedule.Id}'.");
        }

        if (!string.Equals(schedule.Version, request.CommissionScheduleVersion, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Broker fee schedule '{schedule.Id}' is pinned to version '{request.CommissionScheduleVersion}', but this host carries '{schedule.Version}'. " +
                "Re-pin the request to the current version to run it as a new experiment; results under different schedule versions are not comparable.");
        }

        if (EquityRefusal(schedule) is { } refusal)
        {
            throw new InvalidOperationException(
                $"Broker fee schedule '{schedule.Id}' cannot be used in a native backtest: {refusal}");
        }

        return schedule;
    }

    /// <summary>
    /// Why the native engine cannot apply <paramref name="schedule"/>, or <c>null</c> when it prices
    /// both sides of a US cash-equity order in USD.
    /// </summary>
    public static string? EquityRefusal(IBrokerFeeSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        foreach (var side in new[] { FeeOrderSide.Buy, FeeOrderSide.Sell })
        {
            var outcome = schedule.Quote(new BrokerFeeRequest(
                FeeInstrumentClass.Equity, NativeMarket, side, Quantity: 100m, Price: 10m, NativeCurrency));
            if (!outcome.IsSupported)
                return $"it does not price US equities ({outcome.UnsupportedReason})";
            if (!string.Equals(outcome.Currency, NativeCurrency, StringComparison.OrdinalIgnoreCase))
                return $"it charges US equities in {outcome.Currency}, not {NativeCurrency}";
        }

        return null;
    }

    /// <summary>
    /// Refuses symbols whose lots are not shares: fund units and face-value bonds have no reading
    /// under an equity commission schedule, so charging them as shares would invent a fee.
    /// </summary>
    public static void RequireShareLots(
        IBrokerFeeSchedule schedule,
        IReadOnlyDictionary<string, (SecurityLotUnitKind UnitKind, decimal Multiplier)> lotConventions)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(lotConventions);
        var refused = lotConventions
            .Where(static pair => pair.Value.UnitKind != SecurityLotUnitKind.Shares || pair.Value.Multiplier != 1m)
            .Select(static pair => $"{pair.Key} ({pair.Value.UnitKind})")
            .OrderBy(static text => text, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (refused.Length > 0)
        {
            throw new NotSupportedException(
                $"Broker fee schedule '{schedule.Id}' prices US cash equities only and cannot charge {string.Join(", ", refused)}. " +
                "Remove these symbols or use a per-share, percentage or free commission kind.");
        }
    }

    /// <summary>The <paramref name="request"/> with <paramref name="scheduleId"/> selected at the version this host carries.</summary>
    public static BacktestRequest Pin(BacktestRequest request, string scheduleId)
    {
        ArgumentNullException.ThrowIfNull(request);
        var schedule = BrokerFeeScheduleCatalog.Find(scheduleId)
            ?? throw new ArgumentException($"Unknown broker fee schedule '{scheduleId}'.", nameof(scheduleId));
        return request with
        {
            CommissionKind = BacktestCommissionKind.BrokerSchedule,
            CommissionScheduleId = schedule.Id,
            CommissionScheduleVersion = schedule.Version
        };
    }
}
