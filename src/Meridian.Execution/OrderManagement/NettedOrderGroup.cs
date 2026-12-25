using Meridian.Execution.Sdk;

namespace Meridian.Execution.OrderManagement;

/// <summary>
/// One combined order routed for several same-side strategy orders, and the allocation of its
/// executions back to them. Each report for the combined order is turned into one report per
/// originating order, carrying that order's own cumulative quantity and cumulative average price,
/// so the OMS books every run's fill on the run's own order exactly as if it had been routed alone.
/// <para>
/// Allocation is proportional to requested quantity and monotone: an originating order's allocated
/// quantity never decreases, never exceeds what it asked for, and equals it exactly once the
/// combined order is fully filled. Whole units go to the largest remaining shortfall; ties go to
/// the earlier order. Reports may arrive out of order (submit acknowledgement versus stream), so a
/// report that does not advance the combined cumulative quantity changes nothing.
/// </para>
/// </summary>
internal sealed class NettedOrderGroup
{
    private readonly Lock _sync = new();
    private readonly string[] _orderIds;
    private readonly decimal[] _quantities;
    private readonly decimal[] _allocated;
    private readonly decimal[] _cost;
    private readonly bool[] _unpriced;
    private readonly OrderStatus?[] _reportedStatus;
    private readonly decimal _total;
    private decimal _filled;
    private decimal _filledCost;
    private OrderStatus _status = OrderStatus.PendingNew;
    private ExecutionReportType _reportType = ExecutionReportType.New;
    private string? _brokerOrderId;
    private Task<ExecutionReport>? _cancellation;

    internal NettedOrderGroup(string windowId, string combinedOrderId, IReadOnlyList<(string OrderId, decimal Quantity)> members)
    {
        ArgumentNullException.ThrowIfNull(members);
        if (members.Count == 0 || members.Any(member => member.Quantity <= 0m))
            throw new ArgumentException("A combined order needs members with positive quantities.", nameof(members));
        WindowId = windowId;
        CombinedOrderId = combinedOrderId;
        _orderIds = members.Select(member => member.OrderId).ToArray();
        _quantities = members.Select(member => member.Quantity).ToArray();
        _allocated = new decimal[_orderIds.Length];
        _cost = new decimal[_orderIds.Length];
        _unpriced = new bool[_orderIds.Length];
        _reportedStatus = new OrderStatus?[_orderIds.Length];
        _total = _quantities.Sum();
    }

    internal string WindowId { get; }
    internal string CombinedOrderId { get; }
    internal IReadOnlyList<string> MemberOrderIds => _orderIds;
    internal decimal TotalQuantity => _total;

    internal bool Contains(string orderId) => Array.IndexOf(_orderIds, orderId) >= 0;

    internal string? BrokerOrderId
    {
        get { lock (_sync) return _brokerOrderId; }
    }

    internal bool IsTerminal
    {
        get { lock (_sync) return OrderStatusFacts.IsTerminal(_status); }
    }

    /// <summary>
    /// Sends the combined order's cancellation. Callers share a request still in flight or one the
    /// gateway confirmed; a cancellation that was refused or failed is not remembered, so the next
    /// caller (a later sweep) sends it again instead of replaying the refusal.
    /// </summary>
    internal Task<ExecutionReport> CancelOnce(Func<Task<ExecutionReport>> cancel)
    {
        ArgumentNullException.ThrowIfNull(cancel);
        lock (_sync)
        {
            if (_cancellation is { } existing && (!existing.IsCompleted || IsConfirmedCancellation(existing)))
                return existing;
            return _cancellation = Task.Run(cancel);
        }
    }

    private static bool IsConfirmedCancellation(Task<ExecutionReport> cancellation) =>
        cancellation.IsCompletedSuccessfully && cancellation.Result.ReportType is not ExecutionReportType.CancelRejected;

    /// <summary>
    /// Applies a combined-order report and returns the per-order reports it produces. With
    /// <paramref name="includeUnchanged"/> every originating order gets a report (used for the
    /// submit acknowledgement each caller awaits); otherwise only orders whose fill or status moved.
    /// </summary>
    internal IReadOnlyDictionary<string, ExecutionReport> Apply(ExecutionReport report, bool includeUnchanged)
    {
        ArgumentNullException.ThrowIfNull(report);
        lock (_sync)
        {
            _brokerOrderId ??= !string.IsNullOrWhiteSpace(report.GatewayOrderId) ? report.GatewayOrderId
                : !string.Equals(report.OrderId, CombinedOrderId, StringComparison.Ordinal) ? report.OrderId : null;

            var deltas = new decimal[_orderIds.Length];
            var cumulative = Math.Min(_total, report.FilledQuantity);
            var increment = cumulative - _filled;
            decimal? unitPrice = null;
            if (increment > 0m)
            {
                if (report.FillPrice is { } price && price > 0m)
                {
                    var incrementCost = report.FillPriceIsCumulativeAverage
                        ? (cumulative * price) - _filledCost
                        : increment * price;
                    unitPrice = incrementCost > 0m ? incrementCost / increment : price;
                }

                Distribute(cumulative, increment, deltas);
                for (var i = 0; i < deltas.Length; i++)
                {
                    if (deltas[i] <= 0m)
                        continue;
                    _allocated[i] += deltas[i];
                    if (unitPrice is { } unit)
                        _cost[i] += deltas[i] * unit;
                    else
                        _unpriced[i] = true;
                }

                _filledCost += unitPrice is { } paid ? increment * paid : 0m;
                _filled = cumulative;
            }

            AdvanceStatus(report);
            var fees = (Commission: Split(report.Commission, deltas), Fees: Split(report.Fees, deltas),
                Slippage: Split(report.SlippageCost, deltas));
            var reports = new Dictionary<string, ExecutionReport>(StringComparer.Ordinal);
            for (var i = 0; i < _orderIds.Length; i++)
            {
                var (status, type) = MemberStatus(i);
                var changed = deltas[i] > 0m || _reportedStatus[i] != status;
                if (!changed && !includeUnchanged)
                    continue;
                _reportedStatus[i] = status;
                reports[_orderIds[i]] = report with
                {
                    OrderId = _orderIds[i],
                    ClientOrderId = _orderIds[i],
                    GatewayOrderId = null,
                    ReportType = type,
                    OrderStatus = status,
                    OrderQuantity = _quantities[i],
                    FilledQuantity = _allocated[i],
                    LastFillQuantity = deltas[i] > 0m ? deltas[i] : null,
                    // The order's own cumulative average, so the OMS derives each increment's
                    // price from cumulative economics whatever order the reports land in.
                    FillPrice = _allocated[i] > 0m && !_unpriced[i] ? _cost[i] / _allocated[i] : null,
                    FillPriceIsCumulativeAverage = _allocated[i] > 0m && !_unpriced[i],
                    Commission = fees.Commission?[i],
                    Fees = fees.Fees?[i],
                    SlippageCost = fees.Slippage?[i],
                    ExecutionId = report.ExecutionId is { Length: > 0 } execution ? $"{execution}/{_orderIds[i]}" : null,
                    BrokerActivityId = report.BrokerActivityId is { Length: > 0 } activity ? $"{activity}/{_orderIds[i]}" : null,
                    AccountingFillId = null,
                    ChildOrders = null,
                    ReplacesOrderId = null,
                    CandidateGatewayOrderId = null,
                    CandidateClientOrderId = null,
                    RejectReason = status is OrderStatus.Rejected ? report.RejectReason : null
                };
            }

            return reports;
        }
    }

    /// <summary>The allocated cumulative quantity of one originating order.</summary>
    internal decimal AllocatedQuantity(string orderId)
    {
        lock (_sync)
        {
            var index = Array.IndexOf(_orderIds, orderId);
            return index < 0 ? 0m : _allocated[index];
        }
    }

    private void AdvanceStatus(ExecutionReport report)
    {
        if (_filled >= _total)
        {
            _status = OrderStatus.Filled;
            _reportType = ExecutionReportType.Fill;
            return;
        }

        if (OrderStatusFacts.IsTerminal(_status))
            return;
        // A cancel refusal or a pending amendment report is not the order's lifecycle state.
        if (report.ReportType is ExecutionReportType.CancelRejected or ExecutionReportType.ModificationRejected
            or ExecutionReportType.ModificationPending)
            return;
        if (report.OrderStatus is OrderStatus.Filled or OrderStatus.PartiallyFilled)
        {
            _status = OrderStatus.PartiallyFilled;
            _reportType = ExecutionReportType.PartialFill;
            return;
        }

        if (report.OrderStatus is OrderStatus.PendingNew && _status is not OrderStatus.PendingNew)
            return;
        _status = report.OrderStatus;
        _reportType = report.ReportType;
    }

    private (OrderStatus Status, ExecutionReportType Type) MemberStatus(int index)
    {
        if (_allocated[index] >= _quantities[index])
            return (OrderStatus.Filled, ExecutionReportType.Fill);
        if (OrderStatusFacts.IsTerminal(_status))
            return (_status, _status switch
            {
                OrderStatus.Cancelled => ExecutionReportType.Cancelled,
                OrderStatus.Expired => ExecutionReportType.Expired,
                OrderStatus.Rejected => ExecutionReportType.Rejected,
                _ => _reportType
            });
        if (_allocated[index] > 0m)
            return (OrderStatus.PartiallyFilled, ExecutionReportType.PartialFill);
        return _status is OrderStatus.PartiallyFilled
            ? (OrderStatus.Accepted, ExecutionReportType.New)
            : (_status, _reportType);
    }

    /// <summary>Allocates <paramref name="increment"/> so each order moves toward its proportional target.</summary>
    private void Distribute(decimal cumulative, decimal increment, decimal[] deltas)
    {
        var targets = new decimal[_orderIds.Length];
        for (var i = 0; i < targets.Length; i++)
            targets[i] = cumulative * _quantities[i] / _total;

        var remaining = increment;
        for (var i = 0; i < targets.Length && remaining > 0m; i++)
        {
            var shortfall = decimal.Floor(Math.Max(0m, targets[i] - _allocated[i]));
            var give = Math.Min(Math.Min(shortfall, _quantities[i] - _allocated[i]), remaining);
            if (give <= 0m)
                continue;
            deltas[i] += give;
            remaining -= give;
        }

        while (remaining > 0m)
        {
            var best = -1;
            for (var i = 0; i < targets.Length; i++)
            {
                if (_quantities[i] - _allocated[i] - deltas[i] <= 0m)
                    continue;
                if (best < 0 || targets[i] - _allocated[i] - deltas[i] > targets[best] - _allocated[best] - deltas[best])
                    best = i;
            }

            if (best < 0)
                break;
            var unit = Math.Min(Math.Min(1m, remaining), _quantities[best] - _allocated[best] - deltas[best]);
            deltas[best] += unit;
            remaining -= unit;
        }
    }

    /// <summary>Splits a per-report amount across the orders that received quantity in that report.</summary>
    private decimal?[]? Split(decimal? amount, decimal[] deltas)
    {
        if (amount is not { } value)
            return null;
        var weights = deltas.Sum() > 0m ? deltas : _quantities;
        var total = weights.Sum();
        var shares = new decimal?[weights.Length];
        var assigned = 0m;
        var last = Array.FindLastIndex(weights, weight => weight > 0m);
        for (var i = 0; i < weights.Length; i++)
        {
            if (weights[i] <= 0m)
            {
                shares[i] = null;
                continue;
            }

            var share = i == last ? value - assigned : decimal.Round(value * weights[i] / total, 10);
            shares[i] = share;
            assigned += share;
        }

        return shares;
    }
}
