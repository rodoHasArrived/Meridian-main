using System.Collections.ObjectModel;

namespace Meridian.Backtesting.Portfolio;

/// <summary>
/// Derived read views of <see cref="SimulatedPortfolio"/>: aggregate positions, account snapshots
/// and equity, with the version-keyed caches that keep per-bar strategy reads cheap.
/// </summary>
internal sealed partial class SimulatedPortfolio
{
    // Rebuilding the aggregate views walks every account, every position, and every lot. The
    // engine reads them through IBacktestContext.PortfolioValue / .Positions, so a strategy that
    // checks its own equity once per bar previously paid a full rebuild per bar.
    //
    // Correctness rests on the mutating surface being closed: UpdateLastPrice, ProcessFill,
    // ApplyAssetEvent, and AccrueDailyInterest are the only members that change the state these
    // views derive from, and _lastPrices is handed out as IReadOnlyDictionary so callers cannot
    // mutate it behind the cache. Each of those four bumps _stateVersion; a missed bump would
    // serve a stale equity, so any new mutating member must bump it too.
    //
    // A price tick is the one mutation that cannot change which positions exist, their quantities,
    // their lots or their cost: it only re-marks the ticked symbol. UpdateLastPrice therefore bumps
    // _priceVersion instead of _stateVersion and records the symbol, so the aggregate positions
    // view re-marks only the symbols ticked since it was built instead of rebuilding every
    // position and copying every lot list on each bar.
    //
    // A fill that leaves its symbol open in its account (non-zero quantity before and after, and
    // the symbol already in the cached view) changes only that symbol's quantity, lots, average
    // cost and realized P&L in that account. Its key keeps its place in every account's position
    // map, so the aggregate view keeps its enumeration order, and ProcessFill re-marks that one
    // symbol the same way. Opening, closing or netting a symbol out across accounts, and every
    // other mutation, still bumps _stateVersion without re-validating the view, which forces a
    // full rebuild.
    private int _stateVersion;
    private int _priceVersion;
    private readonly HashSet<string> _changedSinceCachedPositions = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, Position>? _cachedPositions;
    private Dictionary<string, Position>? _cachedPositionsCore;
    private int _cachedPositionsVersion = -1;
    private IReadOnlyDictionary<string, FinancialAccountSnapshot>? _cachedAccountSnapshots;
    private int _cachedAccountSnapshotsVersion = -1;
    private int _cachedAccountSnapshotsPriceVersion = -1;
    private decimal _cachedEquity;
    private int _cachedEquityVersion = -1;
    private int _cachedEquityPriceVersion = -1;

    private IReadOnlyDictionary<string, Position> BuildAggregatePositions()
    {
        if (_cachedPositions is not null && _cachedPositionsCore is not null && _cachedPositionsVersion == _stateVersion)
        {
            if (_changedSinceCachedPositions.Count == 0)
                return _cachedPositions;

            // Only prices, or quantities of symbols that stayed open, moved since the cache was
            // built. The cached dictionary may already be held by a snapshot or a strategy, so
            // re-marked symbols go into a copy; copying a dictionary preserves its enumeration
            // order, so readers see the same order a full rebuild would produce.
            Dictionary<string, Position>? repriced = null;
            var rebuild = false;
            foreach (var symbol in _changedSinceCachedPositions)
            {
                if (!_cachedPositionsCore.TryGetValue(symbol, out var cached))
                    continue;

                // A fill can net a symbol held in several accounts to zero. A full rebuild then
                // drops it, so do the same rather than re-marking it.
                if (BuildAggregatePosition(cached.Symbol) is not { } position)
                {
                    rebuild = true;
                    break;
                }

                repriced ??= new Dictionary<string, Position>(_cachedPositionsCore, StringComparer.OrdinalIgnoreCase);
                repriced[symbol] = position;
            }

            _changedSinceCachedPositions.Clear();
            if (!rebuild)
            {
                if (repriced is not null)
                {
                    _cachedPositionsCore = repriced;
                    _cachedPositions = new ReadOnlyDictionary<string, Position>(repriced);
                }

                return _cachedPositions;
            }
        }

        // Wrapped before caching: the cached instance is handed to every later reader and to
        // TakeSnapshot, so a caller that casts the returned view to IDictionary and mutates it
        // would otherwise corrupt subsequent reads. Rebuilding per call used to make that
        // harmless; caching does not, so the immutability has to be real.
        var core = BuildAggregatePositionsCore();
        _changedSinceCachedPositions.Clear();
        _cachedPositionsCore = core;
        _cachedPositions = new ReadOnlyDictionary<string, Position>(core);
        _cachedPositionsVersion = _stateVersion;
        return _cachedPositions;
    }

    /// <summary>Rebuilds every aggregate position from account state, bypassing the cache.</summary>
    internal IReadOnlyDictionary<string, Position> RebuildAggregatePositionsForVerification()
        => BuildAggregatePositionsCore();

    /// <summary>
    /// Builds one symbol's aggregate position exactly as <see cref="BuildAggregatePositionsCore"/>
    /// does: the same accounts in the same order, the same per-account position and the same sums.
    /// </summary>
    private Position? BuildAggregatePosition(string symbol)
    {
        var positions = new List<Position>(_accounts.Count);
        foreach (var account in _accounts.Values)
        {
            if (account.Positions.TryGetValue(symbol, out var qty) && qty != 0)
                positions.Add(BuildPosition(account, symbol, qty));
        }

        return positions.Count == 0 ? null : AggregatePositions(symbol, positions);
    }

    private Dictionary<string, Position> BuildAggregatePositionsCore()
    {
        var grouped = new Dictionary<string, List<Position>>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in _accounts.Values)
        {
            foreach (var position in BuildPositions(account).Values)
            {
                if (!grouped.TryGetValue(position.Symbol, out var list))
                {
                    list = [];
                    grouped[position.Symbol] = list;
                }

                list.Add(position);
            }
        }

        var result = new Dictionary<string, Position>(StringComparer.OrdinalIgnoreCase);
        foreach (var (symbol, positions) in grouped)
        {
            if (AggregatePositions(symbol, positions) is { } aggregate)
                result[symbol] = aggregate;
        }

        return result;
    }

    private static Position? AggregatePositions(string symbol, List<Position> positions)
    {
        var totalQty = positions.Sum(static position => position.Quantity);
        if (totalQty == 0)
            return null;

        var totalCost = positions.Sum(position => Math.Abs(position.Quantity) * position.AverageCostBasis);
        var avgCost = positions.Sum(position => Math.Abs(position.Quantity)) == 0
            ? 0m
            : totalCost / positions.Sum(position => Math.Abs(position.Quantity));
        var unrealised = positions.Sum(static position => position.UnrealizedPnl);
        var realised = positions.Sum(static position => position.RealizedPnl);
        // Each per-account position here was built for this aggregate alone and is then dropped,
        // and its lots are already a fresh copy, so a single account's list is used as is rather
        // than copied a second time.
        var openLots = positions.Count == 1
            ? positions[0].OpenLots
            : positions.SelectMany(p => p.OpenLots ?? []).ToList();
        return new Position(symbol, totalQty, avgCost, unrealised, realised,
            openLots is { Count: > 0 } ? openLots : null);
    }

    private IReadOnlyDictionary<string, FinancialAccountSnapshot> BuildAccountSnapshots()
    {
        if (_cachedAccountSnapshots is not null && _cachedAccountSnapshotsVersion == _stateVersion
            && _cachedAccountSnapshotsPriceVersion == _priceVersion)
            return _cachedAccountSnapshots;

        var built = new ReadOnlyDictionary<string, FinancialAccountSnapshot>(BuildAccountSnapshotsCore());
        _cachedAccountSnapshots = built;
        _cachedAccountSnapshotsVersion = _stateVersion;
        _cachedAccountSnapshotsPriceVersion = _priceVersion;
        return built;
    }

    private Dictionary<string, FinancialAccountSnapshot> BuildAccountSnapshotsCore()
    {
        return _accounts.Values.ToDictionary(
            account => account.Account.AccountId,
            account =>
            {
                var positions = BuildPositions(account);
                var (longMv, shortMv, receivable, equity) = ComputeAccountValuation(account);
                var openLots = account.Lots.Values
                    .Concat(account.ShortLots.Values)
                    .SelectMany(static lots => lots)
                    .ToList();
                return new FinancialAccountSnapshot(
                    account.Account.AccountId,
                    account.Account.DisplayName,
                    account.Account.Kind,
                    account.Account.Institution,
                    account.Cash,
                    account.MarginBalance,
                    longMv,
                    shortMv,
                    equity,
                    positions,
                    account.Rules,
                    openLots,
                    account.ClosedLots.View())
                {
                    FunctionalCurrency = _ledger?.Policy?.FunctionalCurrency,
                    DividendReceivable = receivable,
                    UnsettledProceeds = account.UnsettledProceeds
                };
            },
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Values one account from its state: long and short market value at the last price (average
    /// cost when the symbol has not traded), dividend receivable, and equity. Both the account
    /// snapshots and <see cref="ComputeCurrentEquity"/> use this, so they cannot disagree. Positions
    /// are visited in <c>account.Positions</c> order, the order the snapshot's position map uses.
    /// </summary>
    private (decimal LongMarketValue, decimal ShortMarketValue, decimal DividendReceivable, decimal Equity)
        ComputeAccountValuation(AccountState account)
    {
        var longMv = 0m;
        var shortMv = 0m;
        foreach (var (symbol, qty) in account.Positions)
        {
            if (qty == 0)
                continue;

            var value = Money(symbol, qty, _lastPrices.GetValueOrDefault(symbol, account.AvgCost.GetValueOrDefault(symbol, 0m)));
            if (qty > 0)
                longMv += value;
            else
                shortMv += value;
        }

        var receivable = 0m;
        foreach (var entitlement in account.DividendEntitlements.Values)
            receivable += entitlement.Amount;

        return (longMv, shortMv, receivable, account.Cash + longMv + shortMv + receivable);
    }

    private IReadOnlyDictionary<string, Position> BuildPositions(AccountState account)
    {
        var result = new Dictionary<string, Position>(StringComparer.OrdinalIgnoreCase);
        foreach (var (symbol, qty) in account.Positions)
        {
            if (qty == 0)
                continue;

            result[symbol] = BuildPosition(account, symbol, qty);
        }

        return result;
    }

    private Position BuildPosition(AccountState account, string symbol, long qty)
    {
        var avgCost = account.AvgCost.GetValueOrDefault(symbol, 0m);
        var lastPrice = _lastPrices.GetValueOrDefault(symbol, avgCost);
        var realised = account.RealizedPnl.GetValueOrDefault(symbol, 0m);
        IReadOnlyList<OpenLot> openLots;
        if (qty < 0 && account.ShortLots.TryGetValue(symbol, out var shortLots))
            openLots = shortLots.ToList();
        else if (account.Lots.TryGetValue(symbol, out var lots))
            openLots = lots.ToList();
        else
            openLots = Array.Empty<OpenLot>();
        var unrealised = openLots.Count > 0
            ? openLots.Sum(lot => lot.UnrealizedPnl(lastPrice))
            : Money(symbol, qty, lastPrice - avgCost);
        return new Position(symbol, qty, avgCost, unrealised, realised, openLots);
    }
}
