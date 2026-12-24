using System.Globalization;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging;

namespace Meridian.Risk.Rules;

/// <summary>
/// Keeps each strategy run inside the budget it was approved with, so one run cannot use up an
/// account it shares with others. It measures the run's own fills and orders, not the account.
/// <para>
/// An order that only reduces the run's own position is always admitted, whatever the budget says.
/// Anything else is refused when a limit would be passed, or when the run's usage cannot be
/// measured. The loss limit is checked on each order; it does not close positions.
/// </para>
/// </summary>
public sealed class StrategyRunBudgetRule(
    IStrategyRunBudgetSource budgets,
    IPortfolioExposureProvider prices,
    Func<IOrderManager?> orderManagerAccessor,
    ILogger<StrategyRunBudgetRule> logger) : IRiskRule
{
    public const string ExhaustedCode = "SLEEVE_BUDGET_EXHAUSTED";
    public const string LossLimitCode = "SLEEVE_LOSS_LIMIT_REACHED";
    public const string UnavailableCode = "SLEEVE_STATE_UNAVAILABLE";

    /// <inheritdoc />
    public string RuleName => "StrategyRunBudget";

    /// <inheritdoc />
    public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Evaluate(request));
    }

    private RiskValidationResult Evaluate(OrderRequest request)
    {
        var orders = orderManagerAccessor();
        // An amendment is rebuilt without the run id, but the order it amends still has it.
        var runId = request.Metadata?.GetValueOrDefault("runId");
        if (string.IsNullOrWhiteSpace(runId) && request.ClientOrderId is { } amendedId)
            runId = orders?.GetOrder(amendedId)?.RunId;
        if (string.IsNullOrWhiteSpace(runId))
            return RiskValidationResult.NotApplicable();

        // Read before the orders: a fill booked in between is then counted twice, never missed.
        if (budgets.Read(runId) is not { } usage)
            return RiskValidationResult.NotApplicable();
        if (usage.Unavailable is { } unavailable)
            return Refuse(runId, UnavailableCode, $"The run's budget cannot be checked: {unavailable}");
        if (orders is null)
            return Refuse(runId, UnavailableCode, "The run's budget cannot be checked: its working orders are unavailable.");

        var book = new Dictionary<string, SymbolUse>(StringComparer.OrdinalIgnoreCase);
        SymbolUse Use(string symbol)
        {
            if (!book.TryGetValue(symbol, out var use))
                book[symbol] = use = new SymbolUse(prices.TryGetReferencePrice(symbol));
            return use;
        }

        foreach (var (symbol, holding) in usage.Holdings)
        {
            var use = Use(symbol);
            use.Quantity = holding.Quantity;
            use.ValueFactor = holding.ValueFactor;
        }

        var netCash = usage.NetCash;
        var traded = usage.TradedNotional;
        var alreadyFilled = 0m;
        // The table can list one order several times: as it is, as amended, and as a fill in handoff.
        foreach (var states in orders.GetUnitReservingOrders().Concat(orders.GetCompletedOrders(int.MaxValue))
                     .Where(order => string.Equals(order.RunId, runId, StringComparison.Ordinal))
                     .GroupBy(static order => order.OrderId, StringComparer.Ordinal))
        {
            var latest = states.MaxBy(static order => Math.Abs(order.FilledQuantity))!;
            var booked = usage.BookedQuantityByOrder.GetValueOrDefault(states.Key);
            var filled = Math.Max(Math.Abs(latest.FilledQuantity), booked);
            var total = states.Max(static order => OrderStatusFacts.IsTerminal(order.Status)
                ? Math.Abs(order.FilledQuantity) : Math.Abs(order.Quantity));
            var use = Use(latest.Symbol);
            var factor = (latest.UsesFaceValuePercentageOfPar ? 0.01m : 1m) * ContractSizing.MultiplierOrOne(latest.ContractMultiplier);
            var direction = latest.Side == OrderSide.Buy ? 1m : -1m;

            // Filled at the broker, but the run has not booked it yet.
            var unbooked = filled - booked;
            if (unbooked > 0m)
            {
                var fillPrice = latest.AverageFillPrice ?? use.Mark ?? 0m;
                if (fillPrice <= 0m)
                    return Refuse(runId, UnavailableCode, "The run's budget cannot be checked: a recent fill has no price.");
                use.Quantity += direction * unbooked;
                use.ValueFactor ??= factor;
                netCash -= direction * unbooked * fillPrice * factor;
                traded += unbooked * fillPrice * factor;
            }

            if (string.Equals(states.Key, request.ClientOrderId, StringComparison.Ordinal))
            {
                alreadyFilled = filled; // The amended order replaces this one below.
                continue;
            }

            var working = total - filled;
            if (working <= 0m)
                continue;
            if (states.Any(static order => order.RoutedNotional is > 0m || order.Legs is { Count: > 0 }))
                return Refuse(runId, UnavailableCode, "The run's budget cannot be checked: a working order is not sized in units.");
            var stated = states.Max(static order => Math.Max(order.LimitPrice ?? 0m, order.StopPrice ?? 0m));
            var price = Math.Max(stated, use.Mark ?? 0m);
            if (price <= 0m)
                return Refuse(runId, UnavailableCode, $"The run's budget cannot be checked: {latest.Symbol} has a working order and no current price.");
            use.AddWorking(direction, working, working * price * factor);
            traded += working * price * factor;
        }

        var target = Use(request.Symbol);
        var requested = Math.Max(0m, Math.Abs(request.Quantity) - alreadyFilled);
        var isUnits = request.Legs is not { Count: > 0 } && BrokerNotionalMetadata.TryRead(request.Metadata, request.Quantity) is null;
        if (isUnits && target.IsReducedBy(request.Side, requested))
            return RiskValidationResult.ApprovedMeasured(null, null, "reduces the run's own position; its budget does not apply");

        if (OrderNotionalResolver.Resolve(request, prices.GetSnapshot(request.FundAccountId),
                sideAwarePriceLookup: prices.TryGetExecutablePrice) is not { } fullNotional)
            return RiskValidationResult.Unmeasurable(OrderNotionalResolver.UnmeasurableReason);
        var notional = isUnits && request.Quantity != 0m ? fullNotional / Math.Abs(request.Quantity) * requested : fullNotional;

        foreach (var (symbol, use) in book)
        {
            if (use.Quantity != 0m && use.Mark is not > 0m)
                return Refuse(runId, UnavailableCode, $"The run's budget cannot be checked: it holds {symbol}, which has no current price.");
        }

        var loss = Math.Max(0m, -(netCash + book.Values.Sum(static use => use.Value)));
        if (loss >= usage.Budget.MaxLoss)
            return Refuse(runId, LossLimitCode,
                $"The run has lost {Money(loss)}, which reaches its loss limit of {Money(usage.Budget.MaxLoss)}. Only orders that reduce its position are accepted.",
                loss, usage.Budget.MaxLoss);

        if (usage.Budget.MaxCumulativeNotional is { } maxTraded && traded + notional > maxTraded)
            return Refuse(runId, ExhaustedCode,
                $"This order would take the run's total traded value to {Money(traded + notional)}, above its limit of {Money(maxTraded)}.",
                traded + notional, maxTraded);

        target.AddWorking(request.Side == OrderSide.Buy ? 1m : -1m, requested, notional);
        // A combination has no single direction, so its whole value is added.
        var gross = book.Values.Sum(static use => use.WorstGross) + (isUnits ? 0m : notional);
        return gross > usage.Budget.MaxGrossNotional
            ? Refuse(runId, ExhaustedCode,
                $"This order would take the run's positions and working orders to {Money(gross)}, above its limit of {Money(usage.Budget.MaxGrossNotional)}.",
                gross, usage.Budget.MaxGrossNotional)
            : RiskValidationResult.ApprovedMeasured(gross, usage.Budget.MaxGrossNotional, "projected gross value of the run");
    }

    private RiskValidationResult Refuse(string runId, string code, string reason, decimal? observed = null, decimal? limit = null)
    {
        logger.LogWarning("Run budget refused an order for run {RunId}: {Code}", Meridian.Execution.Logging.LogSanitizer.Sanitize(runId), code);
        return RiskValidationResult.Rejected(reason) with { Code = code, ObservedValue = observed, LimitValue = limit };
    }

    private static string Money(decimal amount) => amount.ToString("N2", CultureInfo.InvariantCulture);

    /// <summary>One symbol of the run: what it holds and what its working orders could still do.</summary>
    private sealed class SymbolUse(decimal? mark)
    {
        private decimal _buyQuantity, _sellQuantity, _buyNotional, _sellNotional;

        public decimal? Mark { get; } = mark;
        public decimal Quantity { get; set; }
        public decimal? ValueFactor { get; set; }
        public decimal Value => Quantity * (Mark ?? 0m) * (ValueFactor ?? 1m);

        /// <summary>Orders fill independently, so the worst case is every buy or every sell filling.</summary>
        public decimal WorstGross => Math.Max(Math.Abs(Value), Math.Max(Math.Abs(Value + _buyNotional), Math.Abs(Value - _sellNotional)));

        public void AddWorking(decimal direction, decimal quantity, decimal notional)
        {
            if (direction > 0m)
            {
                _buyQuantity += quantity;
                _buyNotional += notional;
            }
            else
            {
                _sellQuantity += quantity;
                _sellNotional += notional;
            }
        }

        /// <summary>True when the order, with those already working, cannot take the position past flat.</summary>
        public bool IsReducedBy(OrderSide side, decimal quantity) => side switch
        {
            OrderSide.Sell => Quantity > 0m && Quantity - _sellQuantity - quantity >= 0m,
            OrderSide.Buy => Quantity < 0m && Quantity + _buyQuantity + quantity <= 0m,
            _ => false
        };
    }
}
