using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Ledger;

namespace Meridian.Instruments.FixedIncome;

/// <summary>
/// A base run's discount basis read back for one currency: (valuation date, payment date) to factor, or why it is unavailable.
/// </summary>
public sealed record AlmRetainedFactor(Func<DateOnly, DateOnly, decimal?>? Factor, string? Issue);

/// <summary>
/// Splits the economic surplus change between two retained ALM runs into additive effects. It uses the
/// retained position values and liability flows of both runs plus the base run's own discount basis;
/// holdings are never repriced. Liability effects are sequential: flows that fell due, then revised flows, then the
/// later analysis start, then the later discount basis. Another order would split the same total differently.
/// </summary>
public static class AssetLiabilitySurplusAttribution
{
    public const string MethodologyVersion = "alm-surplus-attribution-v1";

    /// <param name="baseline">The earlier retained run.</param>
    /// <param name="compare">The later retained run.</param>
    /// <param name="baseFactors">The base run's discount bases by currency.</param>
    public static IReadOnlyList<AlmSurplusAttributionDto> Build(AssetLiabilityAnalysisResult baseline, AssetLiabilityAnalysisResult compare,
        IReadOnlyDictionary<string, AlmRetainedFactor> baseFactors)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(compare);
        ArgumentNullException.ThrowIfNull(baseFactors);
        return baseline.EconomicPositions.Concat(compare.EconomicPositions).Select(p => p.Currency)
            .Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal)
            .Select(currency => Attribute(baseline, compare, currency, baseFactors.GetValueOrDefault(currency))).ToArray();
    }

    private static AlmSurplusAttributionDto Attribute(AssetLiabilityAnalysisResult baseline, AssetLiabilityAnalysisResult compare,
        string currency, AlmRetainedFactor? basisFactor)
    {
        AlmSurplusAttributionDto Unavailable(string reason) => new(MethodologyVersion, currency, false, false, null, null, null, [], [reason]);
        decimal Money(decimal value) => LedgerCurrencyRounding.RoundCurrency(value, currency);

        if (compare.AnalysisStart < baseline.AnalysisStart)
            return Unavailable("The base run starts after the compared run. Open the earlier run and compare it with the later one.");
        var assets0 = baseline.Assets.Where(a => a.Currency == currency).ToArray();
        var assets1 = compare.Assets.Where(a => a.Currency == currency).ToArray();
        if (assets0.Concat(assets1).Any(a => a.PresentValue is null))
            return Unavailable($"At least one {currency} holding has no retained economic value in one of the runs.");
        var flows0 = baseline.Liabilities.Where(f => f.Currency == currency).ToArray();
        var flows1 = compare.Liabilities.Where(f => f.Currency == currency).ToArray();
        if (flows0.Concat(flows1).Any(f => f.Amount is null || f.PresentValue is null))
            return Unavailable($"At least one {currency} liability flow has no retained economic value in one of the runs.");

        var assetValue0 = assets0.Sum(a => a.PresentValue!.Value);
        var assetValue1 = assets1.Sum(a => a.PresentValue!.Value);
        var liabilityValue0 = flows0.Sum(f => f.PresentValue!.Value);
        var liabilityValue1 = flows1.Sum(f => f.PresentValue!.Value);
        if (!Reconciles(baseline, assetValue0, liabilityValue0) || !Reconciles(compare, assetValue1, liabilityValue1))
            return Unavailable($"Retained {currency} totals do not reconcile with their retained positions and flows.");

        // Liability chain. Every compare-run flow is valued on the base basis at both dates.
        decimal due = 0m, revision = 0m, passage = 0m, basis = 0m;
        var match = MatchFlows(flows0, flows1, compare.AnalysisStart);
        if (flows0.Length > 0 || flows1.Length > 0)
        {
            if (basisFactor is null)
                return Unavailable($"The base run has no {currency} liability discount basis.");
            if (basisFactor.Factor is not { } baseFactor)
                return Unavailable(basisFactor.Issue ?? "The base run's discount basis is unavailable.");
            foreach (var flow in flows0)
                if (baseFactor(baseline.AnalysisStart, flow.PaymentDate) is not { } factor
                    || Math.Abs(factor - flow.DiscountFactor!.Value) > 0.000000000001m * Math.Max(1m, factor))
                    return Unavailable("The base run's retained discount factors cannot be reproduced from its discount basis.");
            decimal revisedAtBase = 0m, revisedRolled = 0m;
            foreach (var flow in flows1)
            {
                if (baseFactor(baseline.AnalysisStart, flow.PaymentDate) is not { } atBase
                    || baseFactor(compare.AnalysisStart, flow.PaymentDate) is not { } rolled)
                    return Unavailable($"The base discount basis does not cover the {flow.PaymentDate:yyyy-MM-dd} payment in the later profile.");
                revisedAtBase += flow.Amount!.Value * atBase;
                revisedRolled += flow.Amount.Value * rolled;
            }
            due = match.Due.Sum(f => f.PresentValue!.Value);
            revision = -(revisedAtBase - (liabilityValue0 - due));
            passage = -(revisedRolled - revisedAtBase);
            basis = -(liabilityValue1 - revisedRolled);
        }

        // Asset chain. Changed face is taken at the base value per face; the rest is revaluation.
        decimal holdings = 0m, revaluation = 0m;
        int added = 0, removed = 0, matured = 0, resized = 0;
        var later = assets1.ToDictionary(a => a.SecurityId);
        foreach (var asset in assets0)
        {
            var value = asset.PresentValue!.Value;
            if (!later.Remove(asset.SecurityId, out var held))
            {
                holdings -= value;
                if (asset.CashFlows.Count > 0 && asset.CashFlows.Max(f => f.PaymentDate) <= compare.AnalysisStart)
                    matured++;
                else
                    removed++;
                continue;
            }
            if (held.SignedOriginalFace != asset.SignedOriginalFace)
                resized++;
            var atBaseValue = value * held.SignedOriginalFace / asset.SignedOriginalFace;
            holdings += atBaseValue - value;
            revaluation += held.PresentValue!.Value - atBaseValue;
        }
        foreach (var asset in later.Values)
        {
            holdings += asset.PresentValue!.Value;
            added++;
        }

        var cash0 = baseline.Ladders.FirstOrDefault(l => l.Currency == currency)?.OpeningLiquidity;
        var cash1 = compare.Ladders.FirstOrDefault(l => l.Currency == currency)?.OpeningLiquidity;
        var includesCash = cash0 is not null && cash1 is not null;
        var surplus0 = Money(assetValue0 - liabilityValue0 + (includesCash ? cash0!.Value : 0m));
        var surplus1 = Money(assetValue1 - liabilityValue1 + (includesCash ? cash1!.Value : 0m));
        var change = surplus1 - surplus0;

        var effects = new List<AlmSurplusEffectDto>
        {
            new(AlmSurplusEffect.HoldingsChange, Money(holdings),
                $"{added} added, {removed} removed, {matured} past final scheduled receipt, {resized} with changed face."),
            new(AlmSurplusEffect.AssetRevaluation, Money(revaluation),
                "Price, curve, carry, coupons paid out and model changes on face held in both runs."),
        };
        if (includesCash)
            effects.Add(new(AlmSurplusEffect.SettledCash, Money(cash1!.Value - cash0!.Value), "Change in the supplied settled opening cash."));
        effects.AddRange([
            new(AlmSurplusEffect.LiabilitiesDue, Money(due),
                $"{match.Due.Count} base flow(s) due by {compare.AnalysisStart:yyyy-MM-dd} and absent from the later profile. Confirm they were paid."),
            new(AlmSurplusEffect.LiabilityRevision, Money(revision),
                $"{match.Added} added, {match.Removed} removed, {match.Revised} re-dated or re-estimated, on the base discount basis."),
            new(AlmSurplusEffect.LiabilityTimePassage, Money(passage),
                $"Analysis start moved {compare.AnalysisStart.DayNumber - baseline.AnalysisStart.DayNumber} day(s) on the base discount basis."),
            new(AlmSurplusEffect.LiabilityDiscountBasis, Money(basis), "Base discount basis replaced by the later run's basis.")
        ]);
        var rounding = change - effects.Sum(e => e.Amount);
        if (rounding != 0m)
            effects.Add(new(AlmSurplusEffect.Rounding, rounding, "Rounded effects against rounded totals."));

        var notes = new List<string>
        {
            "Liability effects are applied in the listed order; another order would split the same total differently. This is arithmetic, not a causal explanation."
        };
        if (!includesCash)
            notes.Add($"Settled {currency} cash is not available in both runs, so only bond and liability values are attributed.");
        if (baseline.LiabilityProfileId != compare.LiabilityProfileId)
            notes.Add("The runs use different liability profiles; the liability revision effect replaces one population with another.");
        if (!baseline.IsComplete || !compare.IsComplete)
            notes.Add("At least one run is incomplete; holdings excluded from a run are not in its totals.");
        return new(MethodologyVersion, currency, true, includesCash, surplus0, surplus1, change, effects, notes);

        // The engine rounded these same sums, so a retained run must reproduce its totals exactly. A currency
        // absent from a run has no position and no flows.
        bool Reconciles(AssetLiabilityAnalysisResult run, decimal assets, decimal liabilities)
            => run.EconomicPositions.FirstOrDefault(p => p.Currency == currency) is not { } position
                || position.AssetValue == Money(assets) && position.LiabilityValue == Money(liabilities);
    }

    private sealed record FlowMatch(IReadOnlyList<AlmLiabilityValuationFlowDto> Due, int Added, int Removed, int Revised);

    /// <summary>
    /// Pairs flows with the same date and amount first, then by flow id. Ids alone are not stable: an
    /// arrangement-derived profile renumbers its remaining flows when the analysis start moves.
    /// </summary>
    private static FlowMatch MatchFlows(IReadOnlyList<AlmLiabilityValuationFlowDto> baseline,
        IReadOnlyList<AlmLiabilityValuationFlowDto> compare, DateOnly laterStart)
    {
        var unmatched = compare.ToLookup(f => (f.PaymentDate, f.Amount)).ToDictionary(g => g.Key, g => new Queue<AlmLiabilityValuationFlowDto>(g));
        var remaining = baseline.Where(f => !(unmatched.TryGetValue((f.PaymentDate, f.Amount), out var same) && same.TryDequeue(out _))).ToArray();
        var changed = unmatched.Values.SelectMany(q => q).ToDictionary(f => f.FlowId, StringComparer.Ordinal);
        var due = new List<AlmLiabilityValuationFlowDto>();
        int removed = 0, revised = 0;
        foreach (var flow in remaining)
        {
            if (changed.Remove(flow.FlowId))
                revised++;
            else if (flow.PaymentDate <= laterStart)
                due.Add(flow);
            else
                removed++;
        }
        return new(due, changed.Count, removed, revised);
    }
}
