using Meridian.Execution.Sdk;
using Meridian.FSharp.Trading;

namespace Meridian.Execution.PaperMatching;

/// <summary>
/// Single-writer, offline paper broker for one symbol. Feed commands and BBO snapshots in
/// chronological order. Only a fresh snapshot can execute orders, never a cached quote.
/// </summary>
public sealed class PaperReplaySession
{
    private sealed class Working(OrderRequest request, DateTimeOffset submitted)
    {
        public OrderRequest Request = request;
        public DateTimeOffset Submitted = submitted;
        public OrderStatus Status;
        public bool Triggered;
        public decimal Filled;
        public decimal Notional;
        public PaperFillCostBreakdown Charged = PaperFillCostBreakdown.Zero;
    }

    private readonly PaperReplayRules _rules;
    private readonly PaperTradingCostModel _cost;
    private readonly List<Working> _working = [];
    private readonly Dictionary<string, Working> _orders = new(StringComparer.Ordinal);
    private readonly List<PaperDecision> _decisions = [];
    private readonly List<string> _evidence = [];
    private DateTimeOffset _now;
    private PaperVenueState _state = PaperVenueState.Open;
    private BboQuotePayload? _lastQuote;
    private decimal _cashChange, _position, _shares, _spread, _costs;

    public PaperReplaySession(PaperReplayRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (string.IsNullOrWhiteSpace(rules.Symbol) || rules.Latency < TimeSpan.Zero ||
            rules.DisplayedFraction is < 0 or > 1 || rules.Tick <= 0 || rules.Lot <= 0 ||
            rules.CommissionPerShare < 0 || rules.SlippageBps < 0)
            throw new ArgumentException("Invalid replay assumptions.", nameof(rules));

        _rules = rules;
        _evidence.Add(rules.Idealized
            ? "Assumed unlimited size at next midpoint, no latency, interruptions or costs."
            : "Assumed price-time priority and refreshed BBO size per snapshot. Queue and deeper liquidity unavailable.");
        _evidence.Add("Assumed sufficient capital and borrow. Mark supplied by caller.");
        _cost = new(new PaperTradingCostOptions
        {
            CommissionMinimum = 0,
            CommissionRate = rules.Idealized ? 0 : rules.CommissionPerShare,
            SlippageBasisPoints = rules.Idealized ? 0 : rules.SlippageBps
        });
    }

    public PaperDecision Submit(DateTimeOffset at, OrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Advance(at);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientOrderId);
        var order = new Working(request, at);
        var reason = !_orders.TryAdd(request.ClientOrderId, order) ? "Duplicate client order ID" : Validate(request);
        if (reason is not null)
            return Record(order, ExecutionReportType.Rejected, OrderStatus.Rejected, reason);

        _working.Add(order);
        return Record(order, ExecutionReportType.New, OrderStatus.Accepted, "Awaiting next eligible quote");
    }

    private string? Validate(OrderRequest r)
    {
        if (_state != PaperVenueState.Open)
            return $"Venue unavailable ({_state})";
        if (!string.Equals(r.Symbol, _rules.Symbol, StringComparison.OrdinalIgnoreCase) ||
            r.SessionIntent is not null || r.Metadata is { Count: > 0 } ||
            r.TrailPrice.HasValue || r.TrailPercent.HasValue ||
            r.OptionContract is not null || r.Legs is { Count: > 0 } || r.PositionIntent is not null ||
            !Enum.IsDefined(r.Side) || !Enum.IsDefined(r.TimeInForce) ||
            r.Type is not (OrderType.Market or OrderType.Limit or OrderType.StopMarket or OrderType.StopLimit))
            return "Unsupported instrument, auction or order terms";
        if (r.Quantity <= 0 || r.Quantity % _rules.Lot != 0)
            return "Invalid lot quantity";
        if ((r.Type is OrderType.Limit or OrderType.StopLimit) != r.LimitPrice.HasValue ||
            (r.Type is OrderType.StopMarket or OrderType.StopLimit) != r.StopPrice.HasValue ||
            r.LimitPrice is <= 0 || r.StopPrice is <= 0 ||
            r.LimitPrice.GetValueOrDefault() % _rules.Tick != 0 ||
            r.StopPrice.GetValueOrDefault() % _rules.Tick != 0)
            return "Invalid price terms or tick";
        return null;
    }

    public PaperDecision Cancel(DateTimeOffset at, string id)
    {
        Advance(at);
        var order = Find(id);
        if (order.Status is not (OrderStatus.Accepted or OrderStatus.PartiallyFilled))
            return Record(order, ExecutionReportType.CancelRejected, order.Status, "Order is terminal");
        if (_state == PaperVenueState.BrokerOffline)
            return Record(order, ExecutionReportType.CancelRejected, order.Status, "Broker offline");
        _working.Remove(order);
        return Record(order, ExecutionReportType.Cancelled, OrderStatus.Cancelled, "Cancelled by caller");
    }

    public PaperDecision Amend(DateTimeOffset at, string id, OrderModification change)
    {
        ArgumentNullException.ThrowIfNull(change);
        Advance(at);
        var order = Find(id);
        if (order.Status is not (OrderStatus.Accepted or OrderStatus.PartiallyFilled))
            return Record(order, ExecutionReportType.ModificationRejected, order.Status, "Order is terminal");
        var updated = order.Request with
        {
            Quantity = change.NewQuantity ?? order.Request.Quantity,
            LimitPrice = change.NewLimitPrice ?? order.Request.LimitPrice,
            StopPrice = change.NewStopPrice ?? order.Request.StopPrice
        };
        var reason = Validate(updated);
        if (reason is not null || updated.Quantity <= order.Filled || change.NewTrail.HasValue ||
            change.ReplacementClientOrderId is not null || (order.Triggered && change.NewStopPrice.HasValue))
            return Record(order, ExecutionReportType.ModificationRejected, order.Status, reason ?? "Invalid replacement");
        order.Request = updated;
        order.Submitted = at;
        _working.Remove(order);
        _working.Add(order);
        return Record(order, ExecutionReportType.Modified, order.Status, "Amended, priority reset");
    }

    private Working Find(string id) => _orders.TryGetValue(id, out var order)
        ? order : throw new KeyNotFoundException("Unknown client order ID.");

    public void SetVenue(DateTimeOffset at, PaperVenueState state)
    {
        Advance(at);
        if (!Enum.IsDefined(state))
            throw new ArgumentOutOfRangeException(nameof(state));
        _evidence.Add($"{at:O} Venue {state}");
        // Ignore interruptions in the baseline, but never infer a new session from them.
        if (_rules.Idealized && state is not (PaperVenueState.Open or PaperVenueState.Closed))
            return;
        _state = state;
        if (state == PaperVenueState.Closed)
        {
            foreach (var order in _working.Where(o => o.Request.TimeInForce != TimeInForce.GoodTilCancelled).ToArray())
            {
                _working.Remove(order);
                Record(order, ExecutionReportType.Expired, OrderStatus.Expired, "Session closed");
            }
        }
    }

    public void Observe(BboQuotePayload quote)
    {
        ArgumentNullException.ThrowIfNull(quote);
        if (!string.Equals(quote.Symbol, _rules.Symbol, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Unexpected replay symbol.", nameof(quote));
        if (quote.Timestamp < _now || (_lastQuote is { } prior &&
            !PaperMarketObservation.AdvancesBook(prior, quote)))
        {
            _evidence.Add($"{quote.Timestamp:O} Stale, ambiguous or repeated quote ignored");
            return;
        }
        Advance(quote.Timestamp);
        _lastQuote = quote;
        if (_state != PaperVenueState.Open || quote.BidPrice <= 0 || quote.AskPrice <= quote.BidPrice ||
            quote.BidSize <= 0 || quote.AskSize <= 0 ||
            quote.BidPrice % _rules.Tick != 0 || quote.AskPrice % _rules.Tick != 0)
        {
            foreach (var o in _working.Where(o => (o.Request.TimeInForce is TimeInForce.ImmediateOrCancel or TimeInForce.FillOrKill)
                && _now > o.Submitted && (_rules.Idealized || _now - o.Submitted >= _rules.Latency)).ToArray())
            {
                _working.Remove(o);
                Record(o, ExecutionReportType.Cancelled, OrderStatus.Cancelled, "No executable quote at arrival");
            }
            _evidence.Add($"{_now:O} No execution ({(_state == PaperVenueState.Open ? "invalid BBO" : _state.ToString())})");
            return;
        }

        var midpoint = (quote.BidPrice + quote.AskPrice) / 2;
        var observation = new PaperMarketObservation
        {
            BidPrice = _rules.Idealized ? midpoint : quote.BidPrice,
            AskPrice = _rules.Idealized ? midpoint : quote.AskPrice
        };
        Match(OrderSide.Buy, quote.AskSize, observation, midpoint);
        Match(OrderSide.Sell, quote.BidSize, observation, midpoint);
    }

    private void Match(OrderSide side, long size, PaperMarketObservation quote, decimal midpoint)
    {
        var available = decimal.Floor(size * _rules.DisplayedFraction / _rules.Lot) * _rules.Lot;
        // Use the historical engine's market/price/time ordering. Amendments move
        // to the back of the working list, which breaks equal-timestamp ties.
        var queue = _working.Where(o => o.Request.Side == side)
            .Select((order, index) => (order, priority: new OrderPriority(
                order.Request.LimitPrice.HasValue, side == OrderSide.Buy,
                order.Request.LimitPrice, order.Submitted, index))).ToArray();
        Array.Sort(queue, static (a, b) => OrderPriority.Compare(a.priority, b.priority));
        foreach (var (order, _) in queue)
        {
            var r = order.Request;
            if (_now <= order.Submitted || (!_rules.Idealized && _now - order.Submitted < _rules.Latency))
            {
                _evidence.Add($"{_now:O} {r.ClientOrderId} Awaiting eligibility");
                continue;
            }
            var match = PaperOrderMatchingPolicy.Evaluate(side, r.Type, r.LimitPrice, r.StopPrice, order.Triggered, quote);
            if (!order.Triggered && match.StopTriggered)
                _evidence.Add($"{_now:O} {r.ClientOrderId} Stop triggered");
            order.Triggered |= match.StopTriggered;
            var remaining = r.Quantity - order.Filled;
            var quantity = _rules.Idealized ? remaining : Math.Min(remaining, available);
            var fok = r.TimeInForce == TimeInForce.FillOrKill;
            if (match.FillPrice is decimal price && quantity > 0 && (!fok || quantity == remaining))
            {
                if (!_rules.Idealized)
                    available -= quantity;
                // As in the shared paper gateway, round charges on the cumulative ticket.
                // Spread is an attribute of this quote, not a second charge to cash.
                var total = order.Filled + quantity;
                var average = (order.Notional + quantity * price) / total;
                var charged = _cost.Compute(total, average, null);
                var costs = charged with
                {
                    Commission = charged.Commission - order.Charged.Commission,
                    Fees = charged.Fees - order.Charged.Fees,
                    SlippageCost = charged.SlippageCost - order.Charged.SlippageCost,
                    SpreadCost = quantity * Math.Abs(price - midpoint)
                };
                order.Charged = charged;
                var signed = side == OrderSide.Buy ? quantity : -quantity;
                _cashChange -= signed * price + costs.ExplicitCost;
                _position += signed;
                _shares += quantity;
                _spread += costs.SpreadCost;
                _costs += costs.ExplicitCost;
                order.Filled += quantity;
                order.Notional += quantity * price;
                var complete = quantity == remaining;
                Record(order, complete ? ExecutionReportType.Fill : ExecutionReportType.PartialFill,
                    complete ? OrderStatus.Filled : OrderStatus.PartiallyFilled,
                    complete ? "Filled" : "Displayed liquidity exhausted", quantity, price, costs);
                if (complete)
                {
                    _working.Remove(order);
                    continue;
                }
            }
            if (fok || r.TimeInForce == TimeInForce.ImmediateOrCancel)
            {
                _working.Remove(order);
                Record(order, ExecutionReportType.Cancelled, OrderStatus.Cancelled, $"{r.TimeInForce} unfilled balance");
            }
            else if (match.FillPrice is null || quantity == 0)
                _evidence.Add($"{_now:O} {r.ClientOrderId} {(match.FillPrice is null ? "Price not executable" : "No displayed liquidity")}");
        }
    }

    private void Advance(DateTimeOffset at)
    {
        if (at < _now)
            throw new ArgumentOutOfRangeException(nameof(at), "Replay time cannot go backwards.");
        _now = at;
    }

    private PaperDecision Record(Working o, ExecutionReportType type, OrderStatus status, string reason,
        decimal? quantity = null, decimal? price = null, PaperFillCostBreakdown? costs = null)
    {
        var r = o.Request;
        o.Status = status;
        var report = new ExecutionReport
        {
            OrderId = r.ClientOrderId!,
            ClientOrderId = r.ClientOrderId,
            Symbol = r.Symbol,
            Side = r.Side,
            Timestamp = _now,
            ReportType = type,
            OrderStatus = status,
            OrderQuantity = r.Quantity,
            FilledQuantity = o.Filled,
            LastFillQuantity = quantity,
            FillPrice = price,
            Commission = costs?.Commission,
            Fees = costs?.Fees,
            SlippageCost = costs?.SlippageCost,
            RejectReason = type is ExecutionReportType.Rejected or ExecutionReportType.CancelRejected
                or ExecutionReportType.ModificationRejected ? reason : null
        };
        var decision = new PaperDecision(report, o.Filled == 0 ? null : o.Notional / o.Filled, reason);
        _decisions.Add(decision);
        return decision;
    }

    public PaperReplayResult Snapshot(decimal mark)
    {
        if (mark <= 0)
            throw new ArgumentOutOfRangeException(nameof(mark));
        return new(_rules, _cashChange + _position * mark, _position, _shares, _spread, _costs,
            _decisions.ToArray(), _evidence.ToArray());
    }
}
