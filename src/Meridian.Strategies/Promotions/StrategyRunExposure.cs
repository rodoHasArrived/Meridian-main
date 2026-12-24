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
}

/// <summary>A run's own holdings and working orders at one point in time.</summary>
public sealed record StrategyRunExposureSnapshot(
    IReadOnlyList<StrategyRunHolding> Holdings,
    IReadOnlyList<StrategyRunWorkingOrder> WorkingOrders);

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
    public static (string Reason, string Code)? Evaluate(
        decimal budget,
        StrategyRunExposureSnapshot? exposure,
        string symbol,
        Meridian.Execution.Sdk.OrderSide? side,
        decimal quantity,
        string? orderId,
        decimal orderNotional,
        Func<string, decimal?>? mark)
    {
        if (exposure is null || side is not (Meridian.Execution.Sdk.OrderSide.Buy or Meridian.Execution.Sdk.OrderSide.Sell) ||
            quantity <= 0m || mark is null)
            return Unmeasurable("the run's own holdings and working orders are not available");

        var signed = side == Meridian.Execution.Sdk.OrderSide.Buy ? quantity : -quantity;
        var others = exposure.WorkingOrders
            .Where(order => !string.Equals(order.OrderId, orderId, StringComparison.Ordinal))
            .ToArray();
        var heldBySymbol = exposure.Holdings
            .GroupBy(holding => holding.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(holding => holding.Quantity), StringComparer.OrdinalIgnoreCase);

        // Each symbol's holding can be reduced only once. The other working orders against it use up
        // what it can absorb in the order they are listed; whatever they leave is what the new order
        // may reduce, and any excess on either side opens new exposure.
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
        var opening = OpeningPart(symbol, signed);
        if (opening == 0m)
            return null;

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

    private static string Usd(decimal amount) => amount.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    private static (string Reason, string Code) Unmeasurable(string detail) =>
        ($"The run's capital budget cannot be checked: {detail}.", StrategyRunCapitalBudgetCodes.Unmeasurable);
}
