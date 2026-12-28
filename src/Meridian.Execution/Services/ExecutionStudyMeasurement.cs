using Meridian.Execution.PaperMatching;
using Meridian.Execution.Sdk;

namespace Meridian.Execution.Services;

/// <summary>Common side, coverage, charge and timing conventions for journal and replay evidence.</summary>
internal sealed class ExecutionStudyMeasurement(ExecutionStudyWindow window, IEnumerable<ExecutionStudyQuote> quotes)
{
    private readonly ExecutionStudyQuotes _quotes = new(window, quotes);
    private readonly List<ExecutionStudyOrder> _orders = [];
    private readonly List<ExecutionStudyExclusion> _excluded = [];

    internal void Exclude(string id, string? attempt, string reason) => _excluded.Add(new(id, attempt, reason));

    internal void Add(string id, string? attempt, string symbol, Guid? securityId, string? strategy, string? run,
        OrderSide side, DateTimeOffset submitted, decimal requested, OrderMarketReference? decision,
        OrderMarketReference? dispatch, IReadOnlyList<ExecutionStudyFill> fills, ExecutionEndpoint terminal,
        ExecutionStudyPrice? replayMark = null, DecisionResult? replayDecision = null,
        bool unconfirmedActivity = false)
    {
        var direction = side == OrderSide.Buy ? 1m : -1m;
        var filled = fills.Sum(f => f.Quantity);
        var remaining = requested - filled;
        var gaps = new List<string>();
        if (decision is null)
            gaps.Add("no-valid-decision");
        if (dispatch is null && replayMark is null)
            gaps.Add("no-fresh-dispatch-quote");

        var closing = replayMark;
        if (remaining > 0 && closing is null)
        {
            var mark = _quotes.Find(symbol, securityId, submitted, _quotes.Window.AsOf);
            closing = mark.Price;
            if (closing is null)
                gaps.Add($"opportunity-{mark.Coverage}");
        }

        decimal? Charge(Func<ExecutionStudyFill, decimal?> read) =>
            fills.All(f => read(f) is >= 0m) ? fills.Sum(read) : null;
        decimal? Against(OrderMarketReference? reference) => reference is null ? null :
            direction * fills.Sum(f => f.Notional - reference.Price * f.Quantity);

        var cost = new ExecutionShortfall(
            direction * (dispatch?.Price - decision?.Price) * filled,
            Against(dispatch), filled == 0 ? 0m : Against(decision),
            Charge(f => f.Commission), Charge(f => f.Fees), Charge(f => f.SeparateSlippage),
            remaining == 0 ? 0m : direction * remaining * (closing?.Price - decision?.Price));
        if (unconfirmedActivity)
        {
            gaps.Add("unconfirmed-broker-activity");
            cost = new(null, null, null, null, null, null, null);
        }
        else if (cost.Charges is null)
            gaps.Add("charges-incomplete");

        var first = fills.Count == 0 ? terminal : new ExecutionEndpoint(fills[0].At - submitted, ExecutionExit.Filled);
        var completion = remaining > 0 ? terminal : new ExecutionEndpoint(fills[^1].At - submitted, ExecutionExit.Filled);
        var measured = fills.Select(f => f with
        {
            Markouts = _quotes.Window.Horizons.Select(h => Measure(f, h)).ToArray()
        }).ToArray();
        _orders.Add(new(id, attempt, symbol, securityId, strategy, run, side, submitted, requested, filled,
            decision, dispatch, closing, measured, cost, first, completion, gaps, replayDecision));

        ExecutionMarkout Measure(ExecutionStudyFill fill, TimeSpan horizon)
        {
            if (_quotes.Window.AsOf - fill.At < horizon)
                return new(horizon, null, "horizon-not-reached", null, null, null);
            var target = fill.At.ToUniversalTime() + horizon;
            var (mid, coverage) = _quotes.Find(symbol, securityId, fill.At, target);
            if (mid is null)
                return new(horizon, null, coverage, null, null, null);
            return new(horizon, mid, coverage,
                direction * (mid.Price * fill.Quantity - fill.Notional),
                direction * (dispatch?.Price * fill.Quantity - fill.Notional),
                direction * (mid.Price - dispatch?.Price) * fill.Quantity);
        }
    }

    internal ExecutionStudy Report(string basis, Guid? accountId = null, string? scope = null, string? run = null,
        DateTimeOffset? from = null)
    {
        var fills = _orders.SelectMany(o => o.Fills).ToArray();
        ExecutionMarkoutSummary Summary(TimeSpan horizon, int index)
        {
            var eligible = fills.Count(f => _quotes.Window.AsOf - f.At >= horizon);
            var priced = fills.Where(f => f.Markouts[index].FavorableValue.HasValue).ToArray();
            return new(horizon, eligible, priced.Length, priced.Sum(f => f.Quantity),
                priced.Length == 0 ? null : priced.Sum(f => f.Markouts[index].FavorableValue));
        }
        return new(basis, accountId, scope, run, from, _quotes.Window, _orders.AsReadOnly(), _excluded.AsReadOnly(),
            ExecutionIncidenceEstimator.Estimate(_orders.Select(o => o.FirstFill)),
            ExecutionIncidenceEstimator.Estimate(_orders.Select(o => o.Completion)),
            _quotes.Window.Horizons.Select(Summary).ToArray());
    }
}
