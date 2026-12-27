using System.Collections.ObjectModel;

namespace Meridian.Optimization.Portfolio;

internal static class ExpectedShortfallModel
{
    internal static ExpectedShortfallRequest? Snapshot(ExpectedShortfallRequest request, out List<string> issues)
    {
        issues = [];
        if (request.Assets is null || request.Assets.Count is < 1 or > ExpectedShortfallPortfolio.MaximumAssets)
            issues.Add($"Supply 1–{ExpectedShortfallPortfolio.MaximumAssets} assets.");
        if (request.Scenarios is null || request.Scenarios.Count is < 1 or > ExpectedShortfallPortfolio.MaximumScenarios)
            issues.Add($"Supply 1–{ExpectedShortfallPortfolio.MaximumScenarios} complete joint scenarios.");
        if (request.GroupLimits?.Count > ExpectedShortfallPortfolio.MaximumAssets)
            issues.Add($"At most {ExpectedShortfallPortfolio.MaximumAssets} group limits are supported.");
        if (request.Evidence is null)
            issues.Add("Versioned scenario evidence is required.");
        if (issues.Count > 0)
            return null;

        // Capture caller-owned collections once. Later mutation cannot change the problem,
        // its independent verification, or the retained replay inputs.
        ExpectedShortfallRequest snapshot;
        try
        {
            if (request.Assets!.Any(static a => a is null)
                || request.Scenarios!.Any(static s => s is null || s.Returns is null)
                || request.GroupLimits?.Any(static g => g is null || g.AssetIds is null) == true)
            {
                issues.Add("Assets, scenarios, return maps and group members cannot be null.");
                return null;
            }

            snapshot = request with
            {
                Assets = Array.AsReadOnly(request.Assets!.ToArray()),
                Scenarios = Array.AsReadOnly(request.Scenarios!.Select(s => s with
                {
                    Returns = new ReadOnlyDictionary<string, decimal>(
                        new Dictionary<string, decimal>(s.Returns, StringComparer.Ordinal)),
                }).ToArray()),
                GroupLimits = Array.AsReadOnly((request.GroupLimits ?? []).Select(g => g with
                {
                    AssetIds = Array.AsReadOnly(g.AssetIds.ToArray()),
                }).ToArray()),
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            issues.Add($"Scenario inputs could not be captured consistently: {ex.Message}");
            return null;
        }

        Validate(snapshot, issues);
        return issues.Count == 0 ? snapshot : null;
    }

    private static void Validate(ExpectedShortfallRequest request, List<string> issues)
    {
        if (request.Assets.Count is < 1 or > ExpectedShortfallPortfolio.MaximumAssets
            || request.Scenarios.Count is < 1 or > ExpectedShortfallPortfolio.MaximumScenarios
            || request.GroupLimits!.Count > ExpectedShortfallPortfolio.MaximumAssets)
            issues.Add("Input collection size changed while capturing the bounded scenario request.");
        if (request.Currency is not { Length: 3 } || request.Currency.Any(static c => c is < 'A' or > 'Z'))
            issues.Add("Currency must be an explicit uppercase three-letter currency identity.");
        if (request.PortfolioValue <= 0)
            issues.Add("PortfolioValue must be positive in the request currency.");
        if (request.ConfidenceLevel < 0 || request.ConfidenceLevel >= 1)
            issues.Add("ConfidenceLevel must be at least 0 and strictly below 1; it is not the tail probability.");
        if (request.VerificationTolerance < 0 || request.VerificationTolerance > 0.000001m)
            issues.Add("VerificationTolerance must be between 0 and 0.000001 in weight units.");
        if (request.MonetaryTolerance < 0 || request.MonetaryTolerance > 1m)
            issues.Add("MonetaryTolerance must be between 0 and 1 in the request currency.");

        var evidence = request.Evidence;
        if (string.IsNullOrWhiteSpace(evidence.DatasetId) || string.IsNullOrWhiteSpace(evidence.Version)
            || string.IsNullOrWhiteSpace(evidence.SourceReference) || string.IsNullOrWhiteSpace(evidence.ReturnHorizon)
            || string.IsNullOrWhiteSpace(evidence.ReturnBasis)
            || evidence.InformationAsOf == default || !Enum.IsDefined(evidence.Kind))
            issues.Add("Scenario evidence requires dataset identity, version, source, as-of instant, return horizon, return basis and a supported origin kind.");

        var assetIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in request.Assets)
        {
            if (string.IsNullOrWhiteSpace(asset.AssetId) || !assetIds.Add(asset.AssetId))
                issues.Add("Asset identities must be nonempty and unique (ordinal matching).");
            if (!string.Equals(asset.Currency, request.Currency, StringComparison.Ordinal))
                issues.Add($"Asset '{asset.AssetId}' currency differs from the request; FX conversion is unsupported.");
            if (asset.MinWeight < 0 || asset.MaxWeight > 1 || asset.MinWeight > asset.MaxWeight)
                issues.Add($"Asset '{asset.AssetId}' must have 0 <= MinWeight <= MaxWeight <= 1.");
        }

        var scenarioIds = new HashSet<string>(StringComparer.Ordinal);
        var probability = 0m;
        var largestReturn = 0m;
        foreach (var scenario in request.Scenarios)
        {
            if (string.IsNullOrWhiteSpace(scenario.ScenarioId) || !scenarioIds.Add(scenario.ScenarioId))
                issues.Add("Scenario identities must be nonempty and unique.");
            if (scenario.Probability <= 0 || scenario.Probability > 1)
                issues.Add($"Scenario '{scenario.ScenarioId}' probability must be positive and at most 1.");
            else
                probability += scenario.Probability;
            if (scenario.AvailableAt == default || scenario.AvailableAt > evidence.InformationAsOf)
                issues.Add($"Scenario '{scenario.ScenarioId}' was not declared available at the research cutoff.");
            if (evidence.Kind == PortfolioScenarioKind.Historical && scenario.ObservationDate is null)
                issues.Add($"Historical scenario '{scenario.ScenarioId}' needs an observation date.");
            if (scenario.ObservationDate > DateOnly.FromDateTime(scenario.AvailableAt.UtcDateTime))
                issues.Add($"Scenario '{scenario.ScenarioId}' observation date is after its declared availability.");
            if (scenario.Returns.Count != assetIds.Count || !assetIds.SetEquals(scenario.Returns.Keys))
                issues.Add($"Scenario '{scenario.ScenarioId}' must contain exactly one return for every asset, with no unknown identity.");
            foreach (var value in scenario.Returns.Values)
            {
                if (value < -1m)
                    issues.Add($"Scenario '{scenario.ScenarioId}' has a return below -100%; levered/short payoffs are unsupported.");
                else
                    largestReturn = Math.Max(largestReturn, Math.Abs(value));
            }
        }
        if (probability != 1m)
            issues.Add($"Scenario probabilities must sum to exactly 1 in decimal; received {probability}. They are never normalized.");

        var groupNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in request.GroupLimits!)
        {
            if (string.IsNullOrWhiteSpace(group.Name) || !groupNames.Add(group.Name))
                issues.Add("Group names must be nonempty and unique.");
            if (group.MinWeight < 0 || group.MaxWeight > 1 || group.MinWeight > group.MaxWeight)
                issues.Add($"Group '{group.Name}' must have 0 <= MinWeight <= MaxWeight <= 1.");
            if (group.AssetIds.Count == 0 || group.AssetIds.Distinct(StringComparer.Ordinal).Count() != group.AssetIds.Count
                || group.AssetIds.Any(id => !assetIds.Contains(id)))
                issues.Add($"Group '{group.Name}' must contain distinct known asset identities.");
        }

        if (request.PortfolioValue > 0)
        {
            try
            { _ = checked(largestReturn * request.PortfolioValue); }
            catch (OverflowException) { issues.Add("Scenario loss amounts exceed supported decimal monetary precision."); }
        }
    }

    internal static OptimizationProblem Build(ExpectedShortfallRequest request, out decimal lossScale)
    {
        var n = request.Assets.Count;
        var count = n + 1 + request.Scenarios.Count;
        var maximum = request.Scenarios.SelectMany(static s => s.Returns.Values).Max(Math.Abs);
        lossScale = maximum == 0m ? 1m : maximum;
        var scale = (double)lossScale;
        var variables = request.Assets.Select(a => new DecisionVariable($"weight:{a.AssetId}",
            (double)a.MinWeight, (double)a.MaxWeight)).ToList();
        // Long-only fully-invested scenario losses lie in [-scale,+scale]. A minimizer's
        // threshold can therefore be bounded here without removing an optimal allocation.
        variables.Add(new DecisionVariable("loss-threshold", -1, 1));
        variables.AddRange(request.Scenarios.Select(s => new DecisionVariable($"excess:{s.ScenarioId}", 0, double.PositiveInfinity)));
        var objective = new double[count];
        objective[n] = 1;
        var budget = new double[count];
        Array.Fill(budget, 1, 0, n);
        var rows = new List<LinearConstraint> { LinearConstraint.Equal("fully-invested", budget, 1) };
        var means = new double[n];
        var meanCorrections = new double[n];
        for (var s = 0; s < request.Scenarios.Count; s++)
        {
            var scenario = request.Scenarios[s];
            objective[n + 1 + s] = (double)scenario.Probability / (double)(1m - request.ConfidenceLevel);
            var row = new double[count];
            for (var i = 0; i < n; i++)
            {
                var value = scenario.Returns[request.Assets[i].AssetId];
                row[i] = (double)value / scale;
                // Normalize before multiplying: .5m * 1e-28m would round to zero in
                // decimal before scaling. Compensated binary64 sums keep small contributions
                // between opposing normalized returns; original-currency checks remain separate.
                var term = (double)scenario.Probability * row[i];
                var next = means[i] + term;
                meanCorrections[i] += Math.Abs(means[i]) >= Math.Abs(term)
                    ? (means[i] - next) + term : (term - next) + means[i];
                means[i] = next;
            }
            row[n] = 1;
            row[n + 1 + s] = 1;
            rows.Add(LinearConstraint.AtLeast($"scenario:{scenario.ScenarioId}", row, 0));
        }
        if (request.MinimumExpectedReturn is { } minimum)
        {
            var row = new double[count];
            for (var i = 0; i < n; i++)
                row[i] = means[i] + meanCorrections[i];
            rows.Add(LinearConstraint.AtLeast("minimum-expected-return", row, (double)minimum / scale));
        }
        if (request.MaximumExpectedShortfall is { } ceiling)
            rows.Add(LinearConstraint.AtMost("maximum-expected-shortfall", objective.ToArray(), (double)ceiling / scale));
        foreach (var group in request.GroupLimits!)
        {
            var row = new double[count];
            var members = group.AssetIds.ToHashSet(StringComparer.Ordinal);
            for (var i = 0; i < n; i++)
                if (members.Contains(request.Assets[i].AssetId))
                    row[i] = 1;
            rows.Add(new LinearConstraint($"group:{group.Name}", row, (double)group.MinWeight, (double)group.MaxWeight));
        }
        return new OptimizationProblem(ExpectedShortfallPortfolio.ProblemName, variables, objective, rows);
    }
}
