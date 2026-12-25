namespace Meridian.Strategies.Promotions;

/// <summary>
/// Reports what one active strategy run itself holds and has working, for its capital budget.
/// Account-level portfolio state cannot answer this: two runs on one account share it.
/// </summary>
public interface IStrategyRunExposureSource
{
    /// <summary>
    /// The run's own holdings and working orders, or null when they cannot be measured: the run is
    /// not active here, or it does not keep a book of its own fills from a flat start.
    /// </summary>
    StrategyRunExposureSnapshot? CaptureRunExposure(string runId);

    /// <summary>
    /// For an active run that keeps no book of its own (a recovered or restored run, or one
    /// observing a scoped account), what tells its reductions from its opening orders: the holdings
    /// the run observes and trades against, with the run's own working orders. Never carries a
    /// <see cref="StrategyRunExposureSnapshot.Balance"/>: it measures neither the run's exposure nor
    /// its result. Null when the run is not active here, keeps its own book, or the holdings cannot
    /// be read. An order that only reduces these holdings never adds to what is held in the symbol,
    /// although the holding may also belong to other runs trading the same account.
    /// </summary>
    StrategyRunExposureSnapshot? CaptureRunReductionBasis(string runId) => null;
}

/// <summary>A run's own holdings and working orders at one point in time.</summary>
public sealed record StrategyRunExposureSnapshot(
    IReadOnlyList<StrategyRunHolding> Holdings,
    IReadOnlyList<StrategyRunWorkingOrder> WorkingOrders)
{
    /// <summary>
    /// The run book's starting capital and its cash now, read together with <see cref="Holdings"/>,
    /// so the run's own result can be marked. Null when the source cannot report them; a run loss
    /// limit then cannot be checked.
    /// </summary>
    public StrategyRunBookBalance? Balance { get; init; }
}

/// <param name="InitialCapital">The capital the run's book started with.</param>
/// <param name="Cash">
/// The book's cash now: moved by every fill, commission and financing charge the run booked, so
/// cash plus the holdings at mark, less the starting capital, is the run's realized and marked result.
/// </param>
public sealed record StrategyRunBookBalance(decimal InitialCapital, decimal Cash);

/// <param name="Quantity">Signed: positive long, negative short.</param>
/// <param name="ValueFactor">Money per unit of quantity per unit of price.</param>
public sealed record StrategyRunHolding(string Symbol, decimal Quantity, decimal ValueFactor);

/// <summary>
/// An order the run has placed and not yet seen resolved. It is counted at its full quantity: a
/// fill the run has not yet booked would otherwise be missing from both its holdings and its orders.
/// </summary>
/// <param name="OrderId">The OMS order id (the client order id).</param>
/// <param name="SignedQuantity">Positive buy, negative sell.</param>
public sealed record StrategyRunWorkingOrder(string OrderId, string Symbol, decimal SignedQuantity, decimal? LimitPrice);

/// <summary>
/// Checks one order against a run's capital budget. Pure: the caller supplies the run's exposure,
/// the order's terms and notional, and the marks.
/// </summary>
internal static class StrategyRunCapitalBudget
{
    /// <summary>Returns null when the order fits; otherwise the refusal and its code.</summary>
    /// <param name="orderNotional">The order's measured USD notional, already checked positive.</param>
    /// <param name="reductionBasis">
    /// When <paramref name="exposure"/> is null, the holdings the run observes and its working
    /// orders (<see cref="IStrategyRunExposureSource.CaptureRunReductionBasis"/>): an order that
    /// only reduces them is allowed, and anything else is refused as unmeasurable.
    /// </param>
    public static (string Reason, string Code)? Evaluate(
        decimal budget,
        StrategyRunExposureSnapshot? exposure,
        string symbol,
        Meridian.Execution.Sdk.OrderSide? side,
        decimal quantity,
        string? orderId,
        decimal orderNotional,
        Func<string, decimal?>? mark,
        StrategyRunExposureSnapshot? reductionBasis = null)
    {
        if ((exposure ?? reductionBasis) is not { } basis ||
            side is not (Meridian.Execution.Sdk.OrderSide.Buy or Meridian.Execution.Sdk.OrderSide.Sell) || quantity <= 0m)
            return Unmeasurable("the run's own holdings and working orders are not available");

        var (opening, othersOpening) = SplitOpening(basis, symbol, side.Value, quantity, orderId);
        if (opening == 0m)
            return null;
        if (exposure is null || mark is null)
            return Unmeasurable("the run's own holdings and working orders are not available");

        var current = 0m;
        foreach (var holding in exposure.Holdings)
        {
            if (holding.Quantity == 0m)
                continue;
            var price = mark(holding.Symbol);
            if (price is not > 0m)
                return Unmeasurable($"no fresh mark for held {holding.Symbol}");
            current += Math.Abs(holding.Quantity) * price.Value * (holding.ValueFactor > 0m ? holding.ValueFactor : 1m);
        }
        foreach (var (order, orderOpening) in othersOpening)
        {
            if (orderOpening == 0m)
                continue;
            var price = mark(order.Symbol);
            if (price is not > 0m)
                return Unmeasurable($"no fresh mark for working {order.Symbol}");
            current += orderOpening * Math.Max(price.Value, order.LimitPrice ?? 0m);
        }

        var added = orderNotional * opening / quantity;
        var projected = current + added;
        return projected > budget
            ? ($"The order would take the run's gross exposure to {Usd(projected)} USD, above its capital budget of {Usd(budget)} USD.",
                StrategyRunCapitalBudgetCodes.Exceeded)
            : null;
    }

    /// <summary>
    /// How much of an order opens new exposure, and of each other working order, given the run's
    /// holdings. Each symbol's holding can be reduced only once: the other working orders against
    /// it use up what it can absorb in the order they are listed, whatever they leave is what the
    /// new order may reduce, and any excess on either side opens new exposure.
    /// </summary>
    internal static (decimal Opening, (StrategyRunWorkingOrder Order, decimal Opening)[] Others) SplitOpening(
        StrategyRunExposureSnapshot exposure,
        string symbol,
        Meridian.Execution.Sdk.OrderSide side,
        decimal quantity,
        string? orderId)
    {
        var signed = side == Meridian.Execution.Sdk.OrderSide.Buy ? quantity : -quantity;
        var others = exposure.WorkingOrders
            .Where(order => !string.Equals(order.OrderId, orderId, StringComparison.Ordinal))
            .ToArray();
        var heldBySymbol = exposure.Holdings
            .GroupBy(holding => holding.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(holding => holding.Quantity), StringComparer.OrdinalIgnoreCase);

        var remaining = heldBySymbol.ToDictionary(pair => pair.Key, pair => Math.Abs(pair.Value), StringComparer.OrdinalIgnoreCase);
        decimal OpeningPart(string orderSymbol, decimal signedQuantity)
        {
            var size = Math.Abs(signedQuantity);
            if (!heldBySymbol.TryGetValue(orderSymbol, out var heldInSymbol) || heldInSymbol == 0m ||
                Math.Sign(heldInSymbol) == Math.Sign(signedQuantity))
                return size;
            var absorbable = remaining[orderSymbol];
            remaining[orderSymbol] = Math.Max(0m, absorbable - size);
            return Math.Max(0m, size - absorbable);
        }

        var othersOpening = others
            .Select(order => (Order: order, Opening: OpeningPart(order.Symbol, order.SignedQuantity)))
            .ToArray();
        return (OpeningPart(symbol, signed), othersOpening);
    }

    internal static string Usd(decimal amount) => amount.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    private static (string Reason, string Code) Unmeasurable(string detail) =>
        ($"The run's capital budget cannot be checked: {detail}.", StrategyRunCapitalBudgetCodes.Unmeasurable);
}

/// <summary>
/// Checks one order against a run's loss limit. Pure: the caller supplies the run's own book and
/// working orders, the order's terms, and the marks.
/// </summary>
/// <remarks>
/// The run's result is its book's cash plus its holdings at mark, less the capital it started
/// with: realized and marked P&amp;L net of every commission and financing charge the run booked.
/// A long holding is marked at what selling it would fetch and a short at what buying it back
/// would cost. An order that only reduces what the run holds (after the run's other working
/// exits) is always allowed, even when the result cannot be measured; anything else is refused at
/// or beyond the limit, or when the result cannot be measured. A run with no book of its own
/// (recovered or restored) has no measurable result, so every opening order is refused; its
/// reductions are classified against the holdings it observes, and without those every order,
/// exits included, is refused.
/// </remarks>
internal static class StrategyRunLossLimit
{
    /// <summary>Returns null when the order may proceed; otherwise the refusal and its code.</summary>
    /// <param name="reductionBasis">
    /// When <paramref name="exposure"/> is null, the holdings the run observes and its working
    /// orders, used only to tell a reduction from an opening order.
    /// </param>
    public static (string Reason, string Code)? Evaluate(
        decimal limit,
        StrategyRunExposureSnapshot? exposure,
        string symbol,
        Meridian.Execution.Sdk.OrderSide? side,
        decimal quantity,
        string? orderId,
        Func<string, decimal?>? mark,
        Func<string, Meridian.Execution.Sdk.OrderSide, decimal?>? markForSide,
        StrategyRunExposureSnapshot? reductionBasis = null)
    {
        if ((exposure ?? reductionBasis) is not { } basis ||
            side is not (Meridian.Execution.Sdk.OrderSide.Buy or Meridian.Execution.Sdk.OrderSide.Sell) || quantity <= 0m)
            return Unmeasurable("the run's own book is not available");

        var (opening, _) = StrategyRunCapitalBudget.SplitOpening(basis, symbol, side.Value, quantity, orderId);
        if (opening == 0m)
            return null;
        if (exposure is null)
            return Unmeasurable("the run's own book is not available");
        if (exposure.Balance is not { } balance)
            return Unmeasurable("the run's own cash and starting capital are not available");
        if (mark is null && markForSide is null)
            return Unmeasurable("no marks are available");

        var result = balance.Cash - balance.InitialCapital;
        foreach (var holding in exposure.Holdings)
        {
            if (holding.Quantity == 0m)
                continue;
            var exit = holding.Quantity > 0m ? Meridian.Execution.Sdk.OrderSide.Sell : Meridian.Execution.Sdk.OrderSide.Buy;
            var price = markForSide is not null ? markForSide(holding.Symbol, exit) : mark!(holding.Symbol);
            if (price is not > 0m)
                return Unmeasurable($"no fresh mark for held {holding.Symbol}");
            result += holding.Quantity * price.Value * (holding.ValueFactor > 0m ? holding.ValueFactor : 1m);
        }

        var loss = Math.Max(0m, -result);
        return loss >= limit
            ? ($"The run has lost {StrategyRunCapitalBudget.Usd(loss)} USD, at or beyond its loss limit of {StrategyRunCapitalBudget.Usd(limit)} USD; only orders that reduce what it holds are accepted.",
                StrategyRunLossLimitCodes.Reached)
            : null;
    }

    private static (string Reason, string Code) Unmeasurable(string detail) =>
        ($"The run's loss limit cannot be checked: {detail}.", StrategyRunLossLimitCodes.Unmeasurable);
}
