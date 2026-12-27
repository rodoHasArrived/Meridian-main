using System.Globalization;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging;

namespace Meridian.Risk.Rules;

/// <summary>
/// Keeps each strategy run inside the budget it was approved with, so one run cannot use up an
/// account it shares with others. It measures the run's own fills and orders, not the account.
/// <para>
/// An order that only reduces the run's own position is admitted whatever the budget says. That is
/// decided first and on quantities alone, so no missing price can block an exit. Anything else is refused when a limit would be passed, or when the run's usage cannot be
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
        if (orders is null)
            return Refuse(runId, UnavailableCode, "The run's budget cannot be checked: its working orders are unavailable.");

        var runOrders = ReadOrders(orders, runId, usage);
        var isUnits = request.Legs is not { Count: > 0 } && BrokerNotionalMetadata.TryRead(request.Metadata, request.Quantity) is null;
        var exit = isUnits && usage.HoldingsKnown ? ReadExit(request, usage, runOrders) : Exit.No;
        if (exit == Exit.Yes)
            return RiskValidationResult.ApprovedMeasured(null, null, "reduces the run's own position; its budget does not apply");
        var result = Measure(request, runId, usage, runOrders, isUnits);
        return exit == Exit.WaitsForWorkingOrders && !result.IsApproved
            ? result with { RejectReason = $"{result.RejectReason} The run's working orders could already close its {request.Symbol} position. Send this again once their cancellation is confirmed." }
            : result;
    }

    /// <summary>Whether the order can only reduce the run's position, counting what is already working on that side.</summary>
    private static Exit ReadExit(OrderRequest request, StrategyRunBudgetUsage usage, IReadOnlyList<RunOrder> orders)
    {
        var direction = Direction(request.Side);
        var held = usage.Holdings.GetValueOrDefault(request.Symbol)?.Quantity ?? 0m;
        var requested = Math.Abs(request.Quantity);
        var working = 0m;
        foreach (var order in orders)
        {
            // A combination may trade this symbol in one of its legs.
            if (order.Working > 0m && order.HasLegs)
                return Exit.No;
            if (!string.Equals(order.Latest.Symbol, request.Symbol, StringComparison.OrdinalIgnoreCase))
                continue;
            held += Direction(order.Latest.Side) * order.Unbooked;
            if (string.Equals(order.Id, request.ClientOrderId, StringComparison.Ordinal))
                requested = Math.Max(0m, requested - order.Filled);
            else if (order.Working > 0m && !order.IsUnits)
                return Exit.No;
            else if (order.Latest.Side == request.Side)
                working += order.Working;
        }

        var closable = -direction * held;
        return closable <= 0m || requested > closable ? Exit.No
            : requested + working <= closable ? Exit.Yes
            : Exit.WaitsForWorkingOrders;
    }

    private RiskValidationResult Measure(
        OrderRequest request, string runId, StrategyRunBudgetUsage usage, IReadOnlyList<RunOrder> runOrders, bool isUnits)
    {
        if (usage.Unavailable is { } unavailable)
            return Refuse(runId, UnavailableCode, $"The run's budget cannot be checked: {unavailable}");
        var account = prices.GetSnapshot(request.FundAccountId);
        if (account.Currency is { } currency && request.Metadata?.Any(pair =>
                pair.Key.Equals("currency", StringComparison.OrdinalIgnoreCase) && !pair.Value.Equals(currency, StringComparison.OrdinalIgnoreCase)) == true)
            return Refuse(runId, UnavailableCode, $"The run's budget cannot be checked: the order is not in {currency}, the account's currency.");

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
        foreach (var order in runOrders)
        {
            var latest = order.Latest;
            var use = Use(latest.Symbol);
            var factor = (latest.UsesFaceValuePercentageOfPar ? 0.01m : 1m) * ContractSizing.MultiplierOrOne(latest.ContractMultiplier);
            var direction = Direction(latest.Side);

            // Filled at the broker, but the run has not booked it yet.
            var unbooked = order.Unbooked;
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

            if (string.Equals(order.Id, request.ClientOrderId, StringComparison.Ordinal))
            {
                alreadyFilled = order.Filled; // The amended order replaces this one below.
                continue;
            }

            var working = order.Working;
            if (working <= 0m)
                continue;
            if (!order.IsUnits)
                return Refuse(runId, UnavailableCode, "The run's budget cannot be checked: a working order is not sized in units.");
            var price = Math.Max(order.StatedPrice, use.Mark ?? 0m);
            if (price <= 0m)
                return Refuse(runId, UnavailableCode, $"The run's budget cannot be checked: {latest.Symbol} has a working order and no current price.");
            use.AddWorking(direction, working * price * factor);
            traded += working * price * factor;
        }

        var target = Use(request.Symbol);
        var requested = Math.Max(0m, Math.Abs(request.Quantity) - alreadyFilled);
        if (OrderNotionalResolver.Resolve(request, account,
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

        target.AddWorking(Direction(request.Side), notional);
        // A combination has no single direction, so its whole value is added.
        var gross = book.Values.Sum(static use => use.WorstGross) + (isUnits ? 0m : notional);
        return gross > usage.Budget.MaxGrossNotional
            ? Refuse(runId, ExhaustedCode,
                $"This order would take the run's positions and working orders to {Money(gross)}, above its limit of {Money(usage.Budget.MaxGrossNotional)}.",
                gross, usage.Budget.MaxGrossNotional)
            : RiskValidationResult.ApprovedMeasured(gross, usage.Budget.MaxGrossNotional, "projected gross value of the run");
    }

    private static decimal Direction(OrderSide side) => side == OrderSide.Buy ? 1m : -1m;

    /// <summary>The run's orders, once each. The table can list one several times: as it is, as amended, and as a fill in handoff.</summary>
    private static RunOrder[] ReadOrders(IOrderManager orders, string runId, StrategyRunBudgetUsage usage) =>
        [.. orders.GetUnitReservingOrders().Concat(orders.GetCompletedOrders(int.MaxValue))
            .Where(order => string.Equals(order.RunId, runId, StringComparison.Ordinal))
            .GroupBy(static order => order.OrderId, StringComparer.Ordinal)
            .Select(states =>
            {
                var latest = states.MaxBy(static order => Math.Abs(order.FilledQuantity))!;
                var booked = usage.BookedQuantityByOrder.GetValueOrDefault(states.Key);
                var filled = Math.Max(Math.Abs(latest.FilledQuantity), booked);
                var total = states.Max(static order => OrderStatusFacts.IsTerminal(order.Status)
                    ? Math.Abs(order.FilledQuantity) : Math.Abs(order.Quantity));
                var hasLegs = states.Any(static order => order.Legs is { Count: > 0 });
                return new RunOrder(states.Key, latest, filled, filled - booked, Math.Max(0m, total - filled), hasLegs,
                    !hasLegs && !states.Any(static order => order.RoutedNotional is > 0m),
                    states.Max(static order => Math.Max(order.LimitPrice ?? 0m, order.StopPrice ?? 0m)));
            })];

    private enum Exit { No, Yes, WaitsForWorkingOrders }

    /// <param name="Unbooked">Filled at the broker, but not yet booked by the run.</param>
    /// <param name="Working">What can still fill.</param>
    private sealed record RunOrder(
        string Id, OrderState Latest, decimal Filled, decimal Unbooked, decimal Working, bool HasLegs, bool IsUnits, decimal StatedPrice);

    private RiskValidationResult Refuse(string runId, string code, string reason, decimal? observed = null, decimal? limit = null)
    {
        logger.LogWarning("Run budget refused an order for run {RunId}: {Code}", Meridian.Execution.Logging.LogSanitizer.Sanitize(runId), code);
        return RiskValidationResult.Rejected(reason) with { Code = code, ObservedValue = observed, LimitValue = limit };
    }

    private static string Money(decimal amount) => amount.ToString("N2", CultureInfo.InvariantCulture);

    /// <summary>One symbol of the run: what it holds and what its working orders could still do.</summary>
    private sealed class SymbolUse(decimal? mark)
    {
        private decimal _buyNotional, _sellNotional;

        public decimal? Mark { get; } = mark;
        public decimal Quantity { get; set; }
        public decimal? ValueFactor { get; set; }
        public decimal Value => Quantity * (Mark ?? 0m) * (ValueFactor ?? 1m);

        /// <summary>Orders fill independently, so the worst case is every buy or every sell filling.</summary>
        public decimal WorstGross => Math.Max(Math.Abs(Value), Math.Max(Math.Abs(Value + _buyNotional), Math.Abs(Value - _sellNotional)));

        public void AddWorking(decimal direction, decimal notional)
        {
            if (direction > 0m)
                _buyNotional += notional;
            else
                _sellNotional += notional;
        }
    }
}
