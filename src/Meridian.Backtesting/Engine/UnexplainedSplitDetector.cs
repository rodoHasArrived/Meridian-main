namespace Meridian.Backtesting.Engine;

/// <summary>An overnight price move the size of a stock split that no action used by the run explains.</summary>
/// <param name="Symbol">The replayed symbol.</param>
/// <param name="PreviousSession">The last session before the move.</param>
/// <param name="Session">The session that opened at the new price level.</param>
/// <param name="ExpectedOpen">The previous close, restated for the actions the run applied in between.</param>
/// <param name="Open">The observed opening price.</param>
/// <param name="SplitRatio">The matching split ratio, new shares per old share; below one for a reverse split.</param>
/// <param name="ActionApplied">Whether the run applied a split or distribution across this gap.</param>
internal sealed record UnexplainedSplitMove(
    string Symbol,
    DateOnly PreviousSession,
    DateOnly Session,
    decimal ExpectedOpen,
    decimal Open,
    decimal SplitRatio,
    bool ActionApplied);

/// <summary>
/// Compares consecutive daily bars with the corporate actions the run applied, and reports
/// overnight moves that match a common split ratio but have no action to explain them. The usual
/// cause is a split missing from the Security Master, or a recorded split replayed over prices
/// that were already adjusted. This is a screen, not proof: it never changes prices or postings.
/// </summary>
internal sealed class UnexplainedSplitDetector
{
    // Ordinary overnight noise around the exact ratio.
    private const decimal RatioTolerance = 0.04m;

    // Across a longer data gap, ordinary drift can reach a split ratio by itself.
    private const int MaximumGapDays = 10;

    private readonly ILookup<string, AssetEvent> _actions;
    private readonly Func<string, bool> _isShareLike;
    private readonly Dictionary<string, (DateOnly Session, decimal Close)> _previous = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<UnexplainedSplitMove> _moves = [];

    /// <param name="appliedActions">Every action the run applies to positions or cash.</param>
    /// <param name="isShareLike">False for instruments, such as options, that do not split and routinely move this far.</param>
    public UnexplainedSplitDetector(IEnumerable<AssetEvent> appliedActions, Func<string, bool> isShareLike)
    {
        _actions = appliedActions.ToLookup(static action => action.Symbol, StringComparer.OrdinalIgnoreCase);
        _isShareLike = isShareLike;
    }

    public IReadOnlyList<UnexplainedSplitMove> Moves => _moves;

    public void Observe(string symbol, HistoricalBar bar)
    {
        var hasPrevious = _previous.TryGetValue(symbol, out var previous);
        if (hasPrevious && bar.SessionDate <= previous.Session)
            return;

        _previous[symbol] = (bar.SessionDate, bar.Close);
        if (!hasPrevious || previous.Close <= 0m || bar.Open <= 0m || bar.Close <= 0m
            || bar.SessionDate.DayNumber - previous.Session.DayNumber > MaximumGapDays
            || !_isShareLike(symbol))
            return;

        if (!TryRestate(symbol, previous.Session, bar.SessionDate, previous.Close, out var expected, out var actionApplied)
            || MatchSplitRatio(expected / bar.Open) is not { } ratio)
            return;

        // The session must stay nearer the new level than the old one; a bad opening print does not.
        var closeRatio = expected / bar.Close;
        var held = ratio > 1m ? closeRatio * closeRatio > ratio : closeRatio * closeRatio < ratio;
        if (held)
            _moves.Add(new UnexplainedSplitMove(symbol, previous.Session, bar.SessionDate, expected, bar.Open, ratio, actionApplied));
    }

    // Applies the actions in the engine's order: share-count changes first, then cash per new share.
    private bool TryRestate(string symbol, DateOnly after, DateOnly through, decimal close, out decimal expected, out bool actionApplied)
    {
        expected = close;
        actionApplied = false;
        var actions = _actions[symbol]
            .Where(action => DateOnly.FromDateTime(action.EffectiveAt.UtcDateTime) is var date && date > after && date <= through)
            .OrderBy(static action => action.EffectiveAt.UtcDateTime.Date)
            .ThenBy(static action => action.HasPositionTransformation ? 0 : 1);
        foreach (var action in actions)
        {
            if (action.EventType == AssetEventType.Fee)
                continue;

            // Mergers, spin-offs and the like move the price by an amount these terms do not state.
            var statesPriceEffect = action.EventType is AssetEventType.Split or AssetEventType.ReverseSplit
                or AssetEventType.Dividend or AssetEventType.Coupon or AssetEventType.Payment
                or AssetEventType.CashDistribution or AssetEventType.ReturnOfCapital;
            if (!statesPriceEffect || action.PositionFactor <= 0m)
                return false;

            expected = expected / action.PositionFactor - action.CashPerShare;
            actionApplied = true;
        }

        return expected > 0m;
    }

    private static decimal? MatchSplitRatio(decimal move)
    {
        var isReverse = move < 1m;
        var size = isReverse ? 1m / move : move;
        // 3:2 and 5:2, then whole ratios. Smaller splits (5:4, 4:3) look like ordinary bad news.
        decimal[] candidates = [1.5m, 2.5m, Math.Max(2m, Math.Round(size))];
        foreach (var candidate in candidates)
        {
            if (Math.Abs(size / candidate - 1m) <= RatioTolerance)
                return isReverse ? 1m / candidate : candidate;
        }

        return null;
    }
}
