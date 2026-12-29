using System.Globalization;
using Meridian.Backtesting.Sdk.Strategies;

namespace Meridian.Backtesting.Engine;

/// <summary>
/// Replays history before the backtest window to the strategy only (backtesting-010), so
/// indicators with a lookback are formed when the window opens. The strategy receives every
/// warm-up event and a day-end callback for each warm-up day. Orders it places then are
/// discarded and reported to it as terminated, so nothing trades and the portfolio still holds
/// only its initial cash on <see cref="BacktestRequest.From"/>.
/// </summary>
internal sealed class WarmupReplay(DateOnly? warmupFrom, DateOnly from)
{
    private readonly Dictionary<string, DateOnly> _firstDays = new(StringComparer.OrdinalIgnoreCase);
    private DateOnly? _day;

    /// <summary>True until the first event inside the window, or the end of the replay.</summary>
    public bool Active { get; private set; } = warmupFrom is { } start && start < from;

    /// <summary>Warm-up events dispatched to the strategy.</summary>
    public long Events { get; private set; }

    /// <summary>Sessions with at least one warm-up event.</summary>
    public int Days { get; private set; }

    /// <summary>First session with a warm-up event; null when none was replayed.</summary>
    public DateOnly? FirstDay { get; private set; }

    /// <summary>Start of the sealed working set when it cut the requested warm-up short; otherwise null.</summary>
    public DateOnly? SealedStart { get; init; }

    /// <summary>First day every ticker named its current security, and the tickers that changed hands then, when that cut the warm-up short.</summary>
    public (DateOnly Start, IReadOnlyList<string> Tickers)? OwnerStart { get; init; }

    /// <summary>Orders the strategy placed during warm-up, all discarded.</summary>
    public int DiscardedOrders { get; private set; }

    public void AdvanceTo(DateOnly date, IBacktestStrategy strategy, BacktestContext ctx)
    {
        if (_day == date)
            return;
        if (_day is { } previous)
            EndDay(previous, strategy, ctx);
        _day = date;
        FirstDay ??= date;
        Days++;
    }

    /// <summary>Counts an event dispatched to the strategy, under each name its symbol is known by.</summary>
    public void CountEvent(DateOnly date, string symbol, string effectiveSymbol)
    {
        Events++;
        _firstDays.TryAdd(symbol, date);
        _firstDays.TryAdd(effectiveSymbol, date);
    }

    /// <summary>
    /// The actions that changed a symbol's share count after its own first warm-up event, so the
    /// strategy saw its prices from before the change.
    /// </summary>
    public IReadOnlyList<AssetEvent> ShareCountChanges(IEnumerable<AssetEvent> actions) => actions
        .Where(action => action.PositionFactor != 1m
            && _firstDays.TryGetValue(action.Symbol, out var first)
            && DateOnly.FromDateTime(action.EffectiveAt.UtcDateTime) > first)
        .ToArray();

    public void DiscardOrders(IBacktestStrategy strategy, BacktestContext ctx)
    {
        var orders = ctx.DrainPendingOrders();
        // Nothing is working, so a cancellation has nothing to remove; clear it so it cannot
        // reach an order the strategy places once the window opens.
        ctx.ApplyCancellations([]);
        if (orders.Count == 0)
            return;

        DiscardedOrders += orders.Count;
        var observer = strategy as IBacktestOrderTerminationObserver;
        foreach (var order in orders)
            observer?.OnOrderTerminated(order.OrderId);
    }

    /// <summary>Closes the last warm-up day and hands the strategy over to the window.</summary>
    public void Finish(IBacktestStrategy strategy, BacktestContext ctx)
    {
        if (!Active)
            return;
        if (_day is { } last)
            EndDay(last, strategy, ctx);
        _day = null;
        Active = false;
        ctx.IsWarmingUp = false;
    }

    private void EndDay(DateOnly date, IBacktestStrategy strategy, BacktestContext ctx)
    {
        ctx.CurrentDate = date;
        strategy.OnDayEnd(date, ctx);
        DiscardOrders(strategy, ctx);
    }

    /// <summary>Adds what the run knows about splits inside the warm-up, which its prices were not restated for.</summary>
    internal static BiasDisclosureReport WithShareCountDisclosure(
        BiasDisclosureReport disclosure, IReadOnlyList<AssetEvent> changes, string? unreadable)
    {
        const int maximumListed = 5;
        BiasDisclosureItem item;
        if (changes.Count > 0)
        {
            var listed = string.Join("; ", changes.Take(maximumListed).Select(static change =>
                FormattableString.Invariant($"{change.Symbol} {change.EffectiveAt.UtcDateTime:yyyy-MM-dd} ({change.PositionFactor:0.####} new share(s) per old share)")));
            item = new BiasDisclosureItem("warm-up-split", BiasSeverity.Warning,
                $"{changes.Count} split(s) inside the warm-up",
                $"{listed}{(changes.Count > maximumListed ? "; …" : string.Empty)}. The warm-up prices were not restated, so an average or other series "
                + "that carries them into the window mixes prices from before and after the change. Use adjusted prices or start the warm-up after it.");
        }
        else if (unreadable is not null)
        {
            item = new BiasDisclosureItem("warm-up-split", BiasSeverity.Caution,
                "Splits inside the warm-up could not be checked",
                $"The stored corporate actions for the warm-up could not be read: {unreadable} A split there would leave prices from before and after it in the same series.");
        }
        else
        {
            return disclosure;
        }

        return disclosure with
        {
            Items = disclosure.Items.Append(item).OrderByDescending(static entry => entry.Severity).ToList()
        };
    }

    internal static BiasDisclosureItem Disclosure(DateOnly warmupFrom, DateOnly from, WarmupReplay? replay)
    {
        var detail = string.Create(CultureInfo.InvariantCulture,
            $"Warm-up was requested from {warmupFrom:yyyy-MM-dd}. ");
        detail += replay is { FirstDay: { } firstDay }
            ? string.Create(CultureInfo.InvariantCulture,
                $"The strategy saw {replay.Events} event(s) on {replay.Days} session(s), the first on {firstDay:yyyy-MM-dd}, before the window opened on {from:yyyy-MM-dd}. ")
            : string.Create(CultureInfo.InvariantCulture,
                $"No earlier history was replayed, so the strategy started cold on {from:yyyy-MM-dd}. ");
        if (replay?.SealedStart is { } sealedStart)
        {
            detail += string.Create(CultureInfo.InvariantCulture,
                $"The sealed working set starts on {sealedStart:yyyy-MM-dd}, so anything stored before that was not verified or replayed. ");
        }

        if (replay?.OwnerStart is { } owner)
        {
            detail += string.Create(CultureInfo.InvariantCulture,
                $"{string.Join(", ", owner.Tickers.Take(10))}{(owner.Tickers.Count > 10 ? ", …" : string.Empty)} named another security before {owner.Start:yyyy-MM-dd}, so nothing before that was replayed for any symbol. ");
        }

        detail += string.Create(CultureInfo.InvariantCulture, $"Nothing traded and no equity was recorded before {from:yyyy-MM-dd}.");
        if (replay is { DiscardedOrders: > 0 } discarded)
        {
            return new BiasDisclosureItem("warm-up", BiasSeverity.Caution, "Orders placed during warm-up were discarded",
                detail + string.Create(CultureInfo.InvariantCulture,
                    $" {discarded.DiscardedOrders} order(s) placed during warm-up were discarded; a strategy that assumed they were working may behave differently from a live start."));
        }

        if (replay?.OwnerStart is not null)
            return new BiasDisclosureItem("warm-up", BiasSeverity.Caution, "Warm-up cut short where a ticker changed hands", detail);

        if (replay?.SealedStart is not null)
            return new BiasDisclosureItem("warm-up", BiasSeverity.Caution, "Warm-up cut short by the sealed working set", detail);

        return new BiasDisclosureItem("warm-up", BiasSeverity.Info, "Warm-up before the window", detail);
    }
}
