namespace Meridian.Optimization.Portfolio;

/// <summary>Financial verifier over original decimal inputs, independent of the LP's threshold/excess variables.</summary>
internal static class ExpectedShortfallVerifier
{
    internal static ExpectedShortfallPlan? Verify(
        ExpectedShortfallRequest request,
        OptimizationResult optimization,
        decimal lossScale,
        out List<string> issues)
    {
        issues = [];
        try
        { return VerifyFinancialInputs(request, optimization, lossScale, issues); }
        catch (OverflowException)
        {
            issues.Add("Published allocation, scenario loss or currency amount exceeded supported decimal precision.");
            return null;
        }
    }

    private static ExpectedShortfallPlan? VerifyFinancialInputs(
        ExpectedShortfallRequest request, OptimizationResult optimization, decimal lossScale, List<string> issues)
    {
        var checks = new List<PortfolioFinancialConstraintCheck>();
        var weightTolerance = request.VerificationTolerance;
        var returnTolerance = weightTolerance * Math.Min(1m, lossScale);
        void Check(string name, decimal value, decimal? lower, decimal? upper, decimal tolerance, string unit)
        {
            var valid = (lower is null || value >= lower.Value || lower.Value - value <= tolerance)
                && (upper is null || value <= upper.Value || value - upper.Value <= tolerance);
            checks.Add(new(name, value, lower, upper, tolerance, unit, valid));
            if (!valid)
                issues.Add($"Original financial constraint '{name}' failed: value {value}, lower {lower}, upper {upper}, tolerance {tolerance} ({unit}).");
        }

        var allocations = request.Assets.Select((asset, i) =>
        {
            var weight = (decimal)optimization.Solution![i];
            Check($"long-only:{asset.AssetId}", weight, 0, 1, 0, "weight fraction");
            Check($"asset:{asset.AssetId}", weight, asset.MinWeight, asset.MaxWeight, weightTolerance, "weight fraction");
            var amount = weight * request.PortfolioValue;
            Check($"asset-value:{asset.AssetId}", amount, asset.MinWeight * request.PortfolioValue,
                asset.MaxWeight * request.PortfolioValue, request.MonetaryTolerance, request.Currency);
            return new ExpectedShortfallAllocation(asset.AssetId, weight, amount);
        }).ToArray();
        if (issues.Count > 0)
            return null;

        Check("fully-invested", allocations.Sum(static a => a.Weight), 1, 1, weightTolerance, "weight fraction");
        Check("allocated-value-conservation", allocations.Sum(static a => a.AllocatedValue), request.PortfolioValue,
            request.PortfolioValue, request.MonetaryTolerance, request.Currency);
        foreach (var group in request.GroupLimits!)
        {
            var members = group.AssetIds.ToHashSet(StringComparer.Ordinal);
            Check($"group:{group.Name}", allocations.Where(a => members.Contains(a.AssetId)).Sum(static a => a.Weight),
                group.MinWeight, group.MaxWeight, weightTolerance, "weight fraction");
            Check($"group-value:{group.Name}", allocations.Where(a => members.Contains(a.AssetId)).Sum(static a => a.AllocatedValue),
                group.MinWeight * request.PortfolioValue, group.MaxWeight * request.PortfolioValue,
                request.MonetaryTolerance, request.Currency);
        }

        var losses = request.Scenarios.Select(s =>
        {
            var value = allocations.Sum(a => a.Weight * s.Returns[a.AssetId]);
            return new PortfolioScenarioLoss(s.ScenarioId, s.Probability, value, -value, 0, 0);
        }).ToArray();
        // Independently calculate currency losses before collapsing to a return fraction.
        // For example, .25 * 1e-28 rounds to zero as decimal, but an allocation of 2.5e27
        // times that return is a material .25 currency loss. Shared rounding must not certify zero.
        var currencyLosses = request.Scenarios.ToDictionary(static s => s.ScenarioId,
            s => -allocations.Sum(a => a.AllocatedValue * s.Returns[a.AssetId]), StringComparer.Ordinal);
        foreach (var loss in losses)
            Check($"scenario-return-to-currency:{loss.ScenarioId}", loss.Loss * request.PortfolioValue,
                currencyLosses[loss.ScenarioId], currencyLosses[loss.ScenarioId], request.MonetaryTolerance, request.Currency);
        var tail = 1m - request.ConfidenceLevel;
        var remaining = tail;
        var contributions = new Dictionary<string, (decimal Mass, decimal Contribution)>(StringComparer.Ordinal);
        var shortfall = 0m;
        foreach (var loss in losses.OrderByDescending(static l => l.Loss).ThenBy(static l => l.ScenarioId, StringComparer.Ordinal))
        {
            var mass = Math.Min(remaining, loss.Probability);
            // Divide the masses first: mass*loss can underflow decimal for a tiny tail even
            // when its conditional loss is representable. Tied cutoff rows use ordinal identity.
            var contribution = (mass / tail) * loss.Loss;
            shortfall += contribution;
            contributions.Add(loss.ScenarioId, (mass, contribution));
            remaining -= mass;
        }
        Check("tail-mass-completeness", remaining, 0, 0, 0, "probability");

        // Sort currency losses independently too: rounding of tiny return fractions can
        // create ties or change their ordering before multiplication by a large notional.
        remaining = tail;
        var currencyShortfall = 0m;
        foreach (var loss in losses.OrderByDescending(l => currencyLosses[l.ScenarioId])
                     .ThenBy(static l => l.ScenarioId, StringComparer.Ordinal))
        {
            var mass = Math.Min(remaining, loss.Probability);
            currencyShortfall += (mass / tail) * currencyLosses[loss.ScenarioId];
            remaining -= mass;
        }

        // The LP's threshold is not a unique quantile at a probability boundary. Compute the
        // lower quantile separately: the smallest loss with cumulative probability >= confidence.
        var cumulative = 0m;
        var quantile = 0m;
        foreach (var loss in losses.OrderBy(static l => l.Loss).ThenBy(static l => l.ScenarioId, StringComparer.Ordinal))
        {
            cumulative += loss.Probability;
            quantile = loss.Loss;
            if (cumulative >= request.ConfidenceLevel)
                break;
        }

        // Scaling first preserves representable means such as .5*1e-28 + .5*1e-28.
        // A separate monetary calculation detects material precision lost by either path.
        var expectedReturn = losses.Sum(l => l.Probability * (l.Return / lossScale)) * lossScale;
        var currencyExpectedReturn = -losses.Sum(l => l.Probability * currencyLosses[l.ScenarioId]);
        var shortfallAmount = shortfall * request.PortfolioValue;
        var originalObjective = (decimal)optimization.Objective!.Value * lossScale;
        var objectiveAmount = (decimal)optimization.Objective.Value * (lossScale * request.PortfolioValue);
        Check("scenario-tail-objective", originalObjective, shortfall, shortfall, returnTolerance, "simple return fraction");
        Check("return-to-currency-loss-consistency", shortfallAmount, currencyShortfall,
            currencyShortfall, request.MonetaryTolerance, request.Currency);
        Check("scenario-tail-objective-amount", objectiveAmount, currencyShortfall,
            currencyShortfall, request.MonetaryTolerance, request.Currency);
        Check("expected-return-to-currency-consistency", expectedReturn * request.PortfolioValue,
            currencyExpectedReturn, currencyExpectedReturn, request.MonetaryTolerance, request.Currency);
        if (request.MinimumExpectedReturn is { } minimum)
        {
            Check("minimum-expected-return", expectedReturn, minimum, null, returnTolerance, "simple return fraction");
            Check("minimum-expected-return-amount", currencyExpectedReturn, minimum * request.PortfolioValue,
                null, request.MonetaryTolerance, request.Currency);
        }
        if (request.MaximumExpectedShortfall is { } ceiling)
        {
            Check("maximum-expected-shortfall", shortfall, null, ceiling, returnTolerance, "simple return fraction");
            Check("maximum-expected-shortfall-amount", currencyShortfall, null, ceiling * request.PortfolioValue,
                request.MonetaryTolerance, request.Currency);
        }
        if (issues.Count > 0)
            return null;

        var retainedLosses = losses.Select(l => l with
        {
            ProbabilityInTail = contributions[l.ScenarioId].Mass,
            ContributionToExpectedShortfall = contributions[l.ScenarioId].Contribution,
        }).ToArray();
        return new ExpectedShortfallPlan(Array.AsReadOnly(allocations), Array.AsReadOnly(retainedLosses),
            expectedReturn, quantile, shortfall, shortfallAmount, tail, returnTolerance, checks.AsReadOnly());
    }
}
