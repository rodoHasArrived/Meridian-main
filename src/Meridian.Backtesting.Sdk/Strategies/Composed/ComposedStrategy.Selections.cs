using System.Globalization;

namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>What a selection did with one member of its group.</summary>
public enum ComposedSelectionStatus
{
    /// <summary>Chosen, and not held before.</summary>
    Added,

    /// <summary>Chosen again.</summary>
    Kept,

    /// <summary>Held and left as it was, because its price, eligibility, score or size was missing.</summary>
    LeftUnranked,

    /// <summary>Held before and no longer chosen, so sold.</summary>
    Dropped
}

/// <summary>One member of a selection that is, or was until this decision, held.</summary>
/// <param name="Instrument">Alias of the instrument.</param>
/// <param name="Status">What the selection did with it.</param>
/// <param name="Side">Bought, or sold short.</param>
/// <param name="Rank">Rank among the members that could be ranked, 1 for the most preferred; <c>null</c> when it was not ranked.</param>
/// <param name="Score">Its score; <c>null</c> when it was not ranked.</param>
/// <param name="Weight">Target weight, negative when short; <c>null</c> when the position was left alone.</param>
public sealed record ComposedSelectionMember(
    string Instrument, ComposedSelectionStatus Status, TradeLegSide Side, int? Rank, double? Score, decimal? Weight);

public sealed partial class ComposedStrategy
{
    private readonly SelectionState[] _selections;

    private ComposedStrategyEvent? Select(SelectionState state, IBacktestContext ctx)
    {
        var selection = state.Selection;
        var rule = selection.Rule;
        if (IsHalted || (state.LastDay is { } last && _context.TradingDay - last < rule.EveryDays) || !selection.When.IsTrue(_context))
            return null;

        ComposedStrategyEvent Refused(string reason) => new(rule.Name, ComposedStrategyAction.Blocked, reason);

        if (WholeCount(selection.Count) is not { } longCount)
            return Refused("missing_count");
        var shortCount = 0;
        if (selection.ShortCount is not null)
        {
            if (WholeCount(selection.ShortCount) is not { } requested)
                return Refused("missing_count");
            shortCount = requested;
        }

        var keepWithin = 0;
        if (selection.KeepWithin is not null)
        {
            if (WholeCount(selection.KeepWithin) is not { } rank)
                return Refused("missing_keep_within");
            keepWithin = rank;
        }

        if (Fraction(selection.Exposure) is not { } longExposure)
            return Refused("missing_exposure");
        var shortExposure = longExposure;
        if (selection.ShortExposure is not null)
        {
            if (Fraction(selection.ShortExposure) is not { } requested)
                return Refused("missing_exposure");
            shortExposure = requested;
        }

        decimal? maxWeight = null;
        if (selection.MaxWeight is not null)
        {
            if (Fraction(selection.MaxWeight) is not { } limit || limit == 0m)
                return Refused("missing_max_weight");
            maxWeight = limit;
        }

        var ranked = Rank(state, out var unranked, out var unknown);
        if (ranked.Count + unranked.Count < rule.MinimumMembers)
            return Refused("too_few_members");
        // Nothing could be judged, which says nothing about what to hold. A holding known not to
        // qualify is still sold.
        if (ranked.Count == 0 && unknown > 0 && state.Longs.Concat(state.Shorts).All(unranked.Contains))
            return Refused("no_scores");

        // Both books are filled from the same ranking, the short one from its far end.
        var longs = Choose(ranked, longCount, unranked.Count(member => state.Longs.Contains(member)), keepWithin, state.Longs, []);
        var shorts = Choose([.. Enumerable.Reverse(ranked)], shortCount, unranked.Count(member => state.Shorts.Contains(member)), keepWithin, state.Shorts,
            [.. longs.Select(candidate => candidate.Member)]);

        var targets = new Dictionary<int, decimal>();
        Weigh(longs, longCount, longExposure, 1m, unranked.Where(state.Longs.Contains), maxWeight, rule.Unfilled, targets);
        Weigh(shorts, shortCount, shortExposure, -1m, unranked.Where(state.Shorts.Contains), maxWeight, rule.Unfilled, targets);

        var planned = new List<PlannedOrder>();
        foreach (var member in selection.Members)
        {
            var instrument = _instruments[member.Instrument];
            if (unranked.Contains(member.Instrument) || instrument.Close is not { } price)
                continue;
            var chosen = targets.TryGetValue(member.Instrument, out var weight);
            if (!chosen && instrument.Position == 0)
                continue;
            if (PlanTowards(member.Instrument, price, weight, chosen ? rule.Tolerance : 0m) is { } order)
                planned.Add(order);
        }

        var ranks = ranked.Select((candidate, index) => (candidate, Rank: index + 1)).ToDictionary(pair => pair.candidate.Member, pair => (pair.Rank, pair.candidate.Score));
        var members = Describe(state, longs, shorts, unranked, targets, ranks);
        var changed = members.Any(member => member.Status is ComposedSelectionStatus.Added or ComposedSelectionStatus.Dropped);

        state.LastDay = _context.TradingDay;
        state.Longs.RemoveWhere(member => !unranked.Contains(member));
        state.Longs.UnionWith(longs.Select(candidate => candidate.Member));
        state.Shorts.RemoveWhere(member => !unranked.Contains(member));
        state.Shorts.UnionWith(shorts.Select(candidate => candidate.Member));

        // An unfilled order from an earlier decision could still buy a member this one dropped.
        CancelOrders(ctx, order => order.Owner == state && !unranked.Contains(order.Instrument));
        PlacePlan(ctx, state, planned, rule.Order);
        if (planned.Count == 0 && !changed)
            return null;
        return new ComposedStrategyEvent(
            rule.Name, ComposedStrategyAction.Select, FormattableString.Invariant($"{longs.Count + shorts.Count} of {ranked.Count} ranked"), planned.Sum(order => order.Value))
        {
            Members = members
        };
    }

    /// <summary>
    /// Ranks the members that qualify, best first. <paramref name="unranked"/> receives those held
    /// whose data is missing and <paramref name="unknown"/> counts every member with missing data.
    /// </summary>
    private List<Candidate> Rank(SelectionState state, out HashSet<int> unranked, out int unknown)
    {
        unranked = [];
        unknown = 0;
        var candidates = new List<Candidate>();
        foreach (var member in state.Selection.Members)
        {
            if (!member.Membership.Includes(_context.Date))
                continue;

            var eligible = member.Eligible is null ? 1d : member.Eligible.Evaluate(_context);
            if (eligible == 0d)
                continue;
            var score = member.Score.Evaluate(_context);
            var size = member.WeightBy is null ? 1d : member.WeightBy.Evaluate(_context);
            if (eligible is null || score is null || size is null || _instruments[member.Instrument].Close is null)
            {
                unknown++;
                if (state.Longs.Contains(member.Instrument) || state.Shorts.Contains(member.Instrument))
                    unranked.Add(member.Instrument);
                continue;
            }

            if (size > 0d)
                candidates.Add(new Candidate(member.Instrument, score.Value, size.Value));
        }

        // LINQ ordering is stable, so equal scores keep the group's order on every run.
        return state.Selection.Rule.Prefer == SelectionPreference.Highest
            ? [.. candidates.OrderByDescending(candidate => candidate.Score)]
            : [.. candidates.OrderBy(candidate => candidate.Score)];
    }

    /// <summary>Fills the open slots: members already held that rank well enough, then the best of the rest.</summary>
    private static List<Candidate> Choose(
        IReadOnlyList<Candidate> ranked, int count, int occupied, int keepWithin, HashSet<int> held, HashSet<int> taken)
    {
        var slots = Math.Max(0, count - occupied);
        // A holding that could not be ranked keeps its place, so the others compete for the rest.
        var chosen = ranked.Take(Math.Max(keepWithin, count) - occupied)
            .Where(candidate => held.Contains(candidate.Member) && !taken.Contains(candidate.Member))
            .Take(slots)
            .ToHashSet();
        foreach (var candidate in ranked)
        {
            if (chosen.Count >= slots)
                break;
            if (!taken.Contains(candidate.Member))
                chosen.Add(candidate);
        }

        return [.. ranked.Where(chosen.Contains)];
    }

    /// <summary>
    /// Splits one side's exposure across its chosen members in proportion to their size, holding
    /// each to the limit and passing what that cuts to the others.
    /// </summary>
    private void Weigh(
        IReadOnlyList<Candidate> chosen, int count, decimal exposure, decimal sign, IEnumerable<int> unranked,
        decimal? maxWeight, UnfilledSlots unfilled, Dictionary<int, decimal> targets)
    {
        var left = unranked.ToArray();
        if (unfilled == UnfilledSlots.Cash && count > 0)
            exposure *= Math.Min(1m, (decimal)(chosen.Count + left.Length) / count);

        // Positions left alone still use up exposure.
        var budget = exposure;
        if (_context.PortfolioValue > 0m)
            budget -= left.Sum(member => Math.Abs(_instruments[member].Position * (_instruments[member].LastBar?.Close ?? 0m)) / _context.PortfolioValue);
        budget = Math.Max(0m, budget);

        var open = chosen.ToList();
        while (open.Count > 0)
        {
            var total = open.Sum(candidate => candidate.Size);
            decimal Share(Candidate candidate) => budget * (decimal)(candidate.Size / total);
            var over = maxWeight is { } limit ? open.Where(candidate => Share(candidate) > limit).ToList() : [];
            if (over.Count == 0)
            {
                foreach (var candidate in open)
                    targets[candidate.Member] = sign * Share(candidate);
                return;
            }

            foreach (var candidate in over)
            {
                targets[candidate.Member] = sign * maxWeight!.Value;
                budget -= maxWeight.Value;
                open.Remove(candidate);
            }
        }
    }

    private List<ComposedSelectionMember> Describe(
        SelectionState state, IReadOnlyList<Candidate> longs, IReadOnlyList<Candidate> shorts, HashSet<int> unranked,
        Dictionary<int, decimal> targets, Dictionary<int, (int Rank, double Score)> ranks)
    {
        var members = new List<ComposedSelectionMember>();
        void Side(IReadOnlyList<Candidate> chosen, HashSet<int> held, TradeLegSide side)
        {
            ComposedSelectionMember Row(int member, ComposedSelectionStatus status, decimal? weight) => ranks.TryGetValue(member, out var place)
                ? new(_instruments[member].Alias, status, side, place.Rank, place.Score, weight)
                : new(_instruments[member].Alias, status, side, null, null, weight);

            members.AddRange(chosen.Select(candidate => Row(
                candidate.Member, held.Contains(candidate.Member) ? ComposedSelectionStatus.Kept : ComposedSelectionStatus.Added, targets[candidate.Member])));
            members.AddRange(held.Where(unranked.Contains).Order().Select(member => Row(member, ComposedSelectionStatus.LeftUnranked, null)));
            members.AddRange(held.Where(member => !unranked.Contains(member) && !chosen.Any(candidate => candidate.Member == member)).Order()
                .Select(member => Row(member, ComposedSelectionStatus.Dropped, 0m)));
        }

        Side(longs, state.Longs, TradeLegSide.Buy);
        Side(shorts, state.Shorts, TradeLegSide.Sell);
        return members;
    }

    /// <summary>A whole, non-negative number of members; <c>null</c> when it is missing or negative.</summary>
    private int? WholeCount(StrategyExpression expression) =>
        expression.Evaluate(_context) is { } value and >= 0d ? (int)Math.Min(Math.Floor(value), InstrumentGroup.MaxMembers) : null;

    /// <summary>A non-negative weight no larger than any the engine accepts; <c>null</c> otherwise.</summary>
    private decimal? Fraction(StrategyExpression expression) =>
        expression.Evaluate(_context) is { } value and >= 0d and <= 10d ? (decimal)value : null;

    // ------------------------------------------------------------------ //
    //  Orders toward target weights (rebalances and selections)            //
    // ------------------------------------------------------------------ //

    private readonly record struct PlannedOrder(int Instrument, long Quantity, decimal Value);

    /// <summary>The order that moves an instrument to a target weight, or <c>null</c> when it is close enough.</summary>
    private PlannedOrder? PlanTowards(int index, decimal price, decimal weight, decimal tolerance)
    {
        var instrument = _instruments[index];
        var portfolioValue = _context.PortfolioValue;
        var difference = (_definition.AllowShort ? weight : Math.Max(0m, weight)) * portfolioValue - instrument.Position * price;
        if (Math.Abs(difference) < tolerance * portfolioValue)
            return null;

        var quantity = (long)Math.Truncate(difference / price);
        if (!_definition.AllowShort && quantity < 0)
            quantity = Math.Max(quantity, -Math.Max(0L, instrument.Position));
        return quantity == 0 ? null : new PlannedOrder(index, quantity, Math.Abs(quantity) * price);
    }

    /// <summary>Places planned orders, sells first, so the buys they fund are not placed against cash that is not there yet.</summary>
    private void PlacePlan(IBacktestContext ctx, object owner, IReadOnlyList<PlannedOrder> planned, OrderStyle style)
    {
        foreach (var (index, quantity, _) in planned.OrderBy(order => order.Quantity))
            Place(ctx, index, quantity, style, owner, entryLeg: null, expires: false);
    }

    private void CancelOrders(IBacktestContext ctx, Func<WorkingOrder, bool> matches)
    {
        foreach (var (orderId, order) in _orders.ToArray())
        {
            if (matches(order))
            {
                ctx.CancelOrder(orderId);
                _orders.Remove(orderId);
            }
        }
    }

    /// <summary>A member that can be ranked: its instrument, score and relative size.</summary>
    private readonly record struct Candidate(int Member, double Score, double Size);

    private sealed class SelectionState(CompiledSelection selection)
    {
        public CompiledSelection Selection { get; } = selection;
        public int? LastDay { get; set; }

        /// <summary>Members the last decision held long.</summary>
        public HashSet<int> Longs { get; } = [];

        /// <summary>Members the last decision held short.</summary>
        public HashSet<int> Shorts { get; } = [];
    }
}
