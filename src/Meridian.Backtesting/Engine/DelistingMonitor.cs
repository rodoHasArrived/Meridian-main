using Meridian.Backtesting.Portfolio;

namespace Meridian.Backtesting.Engine;

/// <summary>
/// Tracks the last date each symbol produced a market event and, under
/// <see cref="DelistingPolicy.LiquidateAtLastPrice"/>, force-liquidates open positions in symbols
/// whose data has been silent for more than the configured grace period of sessions. This keeps positions in
/// delisted (or otherwise data-dead) names from being marked at a stale price to the end of the
/// run, and records every forced liquidation for the bias-disclosure report.
/// </summary>
internal sealed class DelistingMonitor(DelistingPolicy policy, decimal haircutPercent, int graceDays,
    IReadOnlyCollection<string>? delistedSymbols = null, IReadOnlyDictionary<string, DateOnly>? delistedDataEnds = null)
{
    // Symbols recorded as delisted are liquidated when their data ends whatever the policy, so a
    // run that holds thin names through their gaps still closes a name that really stopped trading.
    // A gap with data after it (delistedDataEnds) is not that end, so the position is held through it.
    private readonly HashSet<string> _delisted = new(delistedSymbols ?? [], StringComparer.OrdinalIgnoreCase);
    private readonly SortedSet<string> _heldStale = new(StringComparer.OrdinalIgnoreCase);
    private readonly decimal _haircutPercent = Math.Clamp(haircutPercent, 0m, 1m);
    private readonly int _graceDays = Math.Max(1, graceDays);
    private readonly Dictionary<string, DateOnly> _lastEventDates = new(StringComparer.OrdinalIgnoreCase);

    // Dates on which any symbol produced data, in ascending order: the run's observed sessions.
    private readonly List<DateOnly> _marketDates = [];
    private readonly List<DelistingLiquidation> _liquidations = [];
    private readonly List<string> _failedLiquidationSymbols = [];

    /// <summary>Forced liquidations applied so far, in simulation order.</summary>
    public IReadOnlyList<DelistingLiquidation> Liquidations => _liquidations;

    /// <summary>Symbols whose forced liquidation was rejected by account rules and remain open.</summary>
    public IReadOnlyList<string> FailedLiquidationSymbols => _failedLiquidationSymbols;

    /// <summary>
    /// Symbols with an open position whose data went silent beyond the grace period and that the
    /// policy, or later data for a symbol recorded as delisted, kept open at a stale mark, in symbol order.
    /// </summary>
    public IReadOnlyCollection<string> HeldStaleSymbols => _heldStale;

    /// <summary>Records that <paramref name="symbol"/> produced a market event on <paramref name="date"/>.</summary>
    public void RecordEvent(string symbol, DateOnly date)
    {
        _lastEventDates[symbol] = date;
        if (_marketDates.Count == 0 || _marketDates[^1] < date)
            _marketDates.Add(date);
        else if (_marketDates[^1] != date && _marketDates.BinarySearch(date) is var index && index < 0)
            _marketDates.Insert(~index, date);
    }

    /// <summary>
    /// Sessions <paramref name="symbol"/> has missed since <paramref name="lastDataDate"/>, up to
    /// and including <paramref name="date"/>.
    /// </summary>
    /// <remarks>
    /// The grace period used to count calendar days, so any market closure longer than it (the
    /// 2001-09-11 closure was six days by the time trading resumed) force-liquidated every open
    /// position (backtesting-002). A missed session is now a date on which some other symbol in the
    /// run produced data. While the whole universe is silent — a closure, or a single-name run
    /// whose data has ended — weekdays stand in for sessions, so a real delisting still liquidates.
    /// </remarks>
    internal int MissedSessions(DateOnly lastDataDate, DateOnly date)
    {
        var after = UpperBound(lastDataDate);
        var through = UpperBound(date);
        var observedSessions = through - after;

        var lastMarketDate = through > 0 ? _marketDates[through - 1] : lastDataDate;
        var silentFrom = lastMarketDate > lastDataDate ? lastMarketDate : lastDataDate;
        return observedSessions + CountWeekdays(silentFrom, date);
    }

    private int UpperBound(DateOnly value)
    {
        var index = _marketDates.BinarySearch(value);
        return index >= 0 ? index + 1 : ~index;
    }

    private static int CountWeekdays(DateOnly afterExclusive, DateOnly throughInclusive)
    {
        var count = 0;
        for (var day = afterExclusive.AddDays(1); day <= throughInclusive; day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                count++;
        }

        return count;
    }

    /// <summary>
    /// Runs the day-end delisting sweep: any open position whose symbol has produced no events for
    /// more than the grace period is closed at the last observed price adjusted by the haircut
    /// (longs receive less, shorts cover higher). Pending orders on liquidated symbols are cancelled.
    /// </summary>
    public void ProcessDayEnd(
        DateOnly date,
        SimulatedPortfolio portfolio,
        List<Order> pendingOrders,
        List<FillEvent> allFills,
        ILogger logger)
    {
        HashSet<string>? liquidatedSymbols = null;
        var dayEndTimestamp = new DateTimeOffset(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);

        foreach (var (accountId, account) in portfolio.GetAccountSnapshots())
        {
            foreach (var (symbol, position) in account.Positions)
            {
                if (position.Quantity == 0)
                    continue;
                if (!_lastEventDates.TryGetValue(symbol, out var lastDataDate))
                    continue;
                if (MissedSessions(lastDataDate, date) <= _graceDays)
                    continue;
                var delisted = _delisted.Contains(symbol);
                var dataResumes = delisted && delistedDataEnds?.GetValueOrDefault(symbol) > date;
                if (dataResumes || (policy != DelistingPolicy.LiquidateAtLastPrice && !delisted))
                {
                    _heldStale.Add(symbol);
                    continue;
                }
                if (!portfolio.LastPrices.TryGetValue(symbol, out var lastPrice) || lastPrice <= 0m)
                    continue;

                var price = Math.Round(
                    position.Quantity > 0
                        ? lastPrice * (1m - _haircutPercent)
                        : lastPrice * (1m + _haircutPercent),
                    4);

                var fill = new FillEvent(
                    Guid.NewGuid(),
                    Guid.Empty,   // administrative fill — not tied to a strategy order
                    symbol,
                    -position.Quantity,
                    price,
                    Commission: 0m,
                    dayEndTimestamp,
                    accountId);

                try
                {
                    portfolio.ProcessFill(fill);
                }
                catch (FillRejectedException ex)
                {
                    // Refused before any state changed; other failures may have applied part of
                    // the fill and are left to end the run.
                    _failedLiquidationSymbols.Add(symbol);
                    logger.LogWarning(ex,
                        "Delisting liquidation for {Symbol} in account {AccountId} was rejected by account rules; the position remains open at a stale mark.",
                        symbol, accountId);
                    continue;
                }

                allFills.Add(fill);
                _liquidations.Add(new DelistingLiquidation(symbol, date, lastDataDate, position.Quantity, price, _haircutPercent));
                (liquidatedSymbols ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(symbol);

                logger.LogWarning(
                    "Symbol {Symbol} produced no data after {LastDataDate}; force-liquidated {Quantity} shares at {Price} on {Date} (haircut {Haircut:P0}).",
                    symbol, lastDataDate, position.Quantity, price, date, _haircutPercent);
            }
        }

        if (liquidatedSymbols is { Count: > 0 })
        {
            pendingOrders.RemoveAll(order => liquidatedSymbols.Contains(order.Symbol));
        }
    }
}
