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

    public void CountEvent() => Events++;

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

        detail += string.Create(CultureInfo.InvariantCulture, $"Nothing traded and no equity was recorded before {from:yyyy-MM-dd}.");
        if (replay is { DiscardedOrders: > 0 } discarded)
        {
            return new BiasDisclosureItem("warm-up", BiasSeverity.Caution, "Orders placed during warm-up were discarded",
                detail + string.Create(CultureInfo.InvariantCulture,
                    $" {discarded.DiscardedOrders} order(s) placed during warm-up were discarded; a strategy that assumed they were working may behave differently from a live start."));
        }

        if (replay?.SealedStart is not null)
            return new BiasDisclosureItem("warm-up", BiasSeverity.Caution, "Warm-up cut short by the sealed working set", detail);

        return new BiasDisclosureItem("warm-up", BiasSeverity.Info, "Warm-up before the window", detail);
    }
}
