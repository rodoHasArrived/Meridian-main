namespace Meridian.Optimization.Portfolio;

/// <summary>
/// Necessary conditions for fully invested portfolios. Outward rounding protects
/// boundary portfolios. No contradiction means only that the solver should run.
/// </summary>
internal static class MinimumVarianceFeasibility
{
    internal static IReadOnlyList<string> Contradictions(MinimumVarianceRequest request)
    {
        var assets = request.Assets;
        var (floor, cap) = Bounds(assets);
        if (cap < 1)
            return [FormattableString.Invariant(
                $"The {assets.Count} asset caps total about {cap:G12}. Budget 1 requires another {1 - cap:G12} of capacity.")];
        if (floor > 1)
            return [FormattableString.Invariant(
                $"The {assets.Count} asset floors total about {floor:G12}, exceeding budget 1 by {floor - 1:G12}.")];

        var reasons = new List<string>();
        foreach (var group in request.GroupLimits ?? [])
        {
            var members = group.Symbols.ToHashSet(StringComparer.Ordinal);
            var inside = Bounds(assets.Where(a => members.Contains(a.Symbol)));
            var outside = Bounds(assets.Where(a => !members.Contains(a.Symbol)));
            // Everyone outside the group must also fit within their own limits.
            var minimum = Math.Max(inside.Floor, Math.BitDecrement(1 - outside.Cap));
            var maximum = Math.Min(inside.Cap, Math.BitIncrement(1 - outside.Floor));
            if (group.MinWeight > maximum)
                reasons.Add(FormattableString.Invariant(
                    $"Group '{group.Name}' needs at least {group.MinWeight:G12}. Asset bounds and the budget allow at most about {maximum:G12}."));
            if (group.MaxWeight < minimum)
                reasons.Add(FormattableString.Invariant(
                    $"Group '{group.Name}' is capped at {group.MaxWeight:G12}. Asset bounds and the budget require at least about {minimum:G12}."));
        }

        if (request.TargetReturn is { } target && ReturnCeiling(assets) is { } ceiling && target > ceiling)
            reasons.Add(FormattableString.Invariant(
                $"Target {target:G12} exceeds an upper bound of about {ceiling:G12} ({request.ReturnUnit}) even before group limits. Gap {target - ceiling:G12}."));
        return reasons;
    }

    private static (double Floor, double Cap) Bounds(IEnumerable<PortfolioAsset> assets)
    {
        double floor = 0, cap = 0;
        foreach (var a in assets)
        {
            floor = Math.BitDecrement(floor + a.MinWeight);
            cap = Math.BitIncrement(cap + a.MaxWeight);
        }
        return (floor, cap);
    }

    private static double? ReturnCeiling(IReadOnlyList<PortfolioAsset> assets)
    {
        // Spend the remaining budget in descending return order to choose a tight
        // reference rate. The bound below is valid for ANY rate, even when rounding
        // changes which security takes the last dollar.
        var remaining = 1 - assets.Sum(a => a.MinWeight);
        if (!double.IsFinite(remaining))
            return null;
        var pivot = 0d;
        foreach (var a in assets.OrderByDescending(a => a.ExpectedReturn))
        {
            pivot = a.ExpectedReturn;
            remaining -= a.MaxWeight - a.MinWeight;
            if (remaining <= 0)
                break;
        }

        // Since sum(w) = 1, return = pivot + sum((mu - pivot) * w).
        // Maximize each term separately, including for shortable assets. Round the
        // difference in the direction that increases its product with the bound.
        var ceiling = pivot;
        foreach (var a in assets)
        {
            if (a.ExpectedReturn == pivot)
                continue;
            var weight = a.ExpectedReturn > pivot ? a.MaxWeight : a.MinWeight;
            if (weight == 0)
                continue;
            var delta = a.ExpectedReturn - pivot;
            var upper = weight > 0 ? Math.BitIncrement(delta) : Math.BitDecrement(delta);
            ceiling = Math.BitIncrement(ceiling + Math.BitIncrement(upper * weight));
            if (!double.IsFinite(ceiling))
                return null;
        }
        return ceiling;
    }
}
