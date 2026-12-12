using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Endpoints;

internal sealed class RetainedPositionComparison
{
    internal List<PositionDiffEntry> Added { get; } = [];
    internal List<PositionDiffEntry> Removed { get; } = [];
    internal List<PositionDiffEntry> Modified { get; } = [];
    internal List<UnresolvedPositionComparison> Unresolved { get; } = [];

    internal static RetainedPositionComparison Build(PortfolioSummary? baseline, PortfolioSummary? target, CancellationToken ct)
    {
        var result = new RetainedPositionComparison();
        if (baseline is null || target is null)
            return result;

        var comparer = StringComparer.OrdinalIgnoreCase;
        var before = baseline.Positions.ToLookup(p => p.Symbol, comparer);
        var after = target.Positions.ToLookup(p => p.Symbol, comparer);
        var baseBasis = baseline.AccountingPositions.ToLookup(p => p.Symbol, comparer);
        var targetBasis = target.AccountingPositions.ToLookup(p => p.Symbol, comparer);
        foreach (var symbol in before.Select(g => g.Key).Union(after.Select(g => g.Key), comparer))
        {
            ct.ThrowIfCancellationRequested();
            var left = before[symbol].ToArray();
            var right = after[symbol].ToArray();
            var baseUnit = ReadUnit(baseBasis[symbol]);
            var targetUnit = ReadUnit(targetBasis[symbol]);
            var reason = left.Length > 1 || right.Length > 1
                ? "Multiple snapshot positions share this symbol."
                : left.Length == 1 && right.Length == 1
                    ? ConflictingBasis(baseBasis[symbol].Concat(targetBasis[symbol]), baseline.LedgerCurrency, target.LedgerCurrency)
                    : null;
            if (reason is not null)
            {
                result.Unresolved.Add(new(symbol, reason, left.Select(row => Observe(row, baseline, baseUnit)).ToArray(),
                    right.Select(row => Observe(row, target, targetUnit)).ToArray()));
                continue;
            }

            var baseRow = left.FirstOrDefault();
            var targetRow = right.FirstOrDefault();
            var baseObservation = baseRow is null ? null : Observe(baseRow, baseline, baseUnit);
            var targetObservation = targetRow is null ? null : Observe(targetRow, target, targetUnit);
            var changes = new List<string>();
            if (baseObservation is not null && targetObservation is not null)
            {
                if (baseObservation.Quantity != targetObservation.Quantity)
                    changes.Add("quantity");
                if (baseObservation.AverageCostBasis != targetObservation.AverageCostBasis)
                    changes.Add("averageCostBasis");
                if (baseObservation.RealizedPnl != targetObservation.RealizedPnl)
                    changes.Add("realizedPnl");
                if (baseObservation.UnrealizedPnl != targetObservation.UnrealizedPnl)
                    changes.Add("unrealizedPnl");
                if (changes.Count == 0)
                    continue;
            }

            var (entries, kind) = baseRow is null ? (result.Added, "Added")
                : targetRow is null ? (result.Removed, "Removed") : (result.Modified, "Modified");
            entries.Add(new(symbol, baseRow?.Quantity ?? 0, targetRow?.Quantity ?? 0,
                baseObservation?.TotalPnl ?? 0m, targetObservation?.TotalPnl ?? 0m, kind)
            {
                BaseObservation = baseObservation,
                TargetObservation = targetObservation,
                ChangedFields = changes
            });
        }
        return result;
    }

    private static PositionDiffObservation Observe(PortfolioPositionSummary row, PortfolioSummary portfolio, string? unit) =>
        new(row.ExactQuantity ?? row.Quantity, row.AverageCostBasis, row.RealizedPnl, row.UnrealizedPnl,
            portfolio.AsOf, portfolio.LedgerCurrency, unit);

    private static string? ReadUnit(IEnumerable<StrategyPositionAccountingEvidence> basis)
    {
        var units = basis.Select(p => p.QuantityUnit).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return units.Length == 1 ? units[0] : null;
    }

    private static string? ConflictingBasis(IEnumerable<StrategyPositionAccountingEvidence> evidence, string? baseCurrency, string? targetCurrency)
    {
        if (!string.IsNullOrWhiteSpace(baseCurrency) && !string.IsNullOrWhiteSpace(targetCurrency)
            && !string.Equals(baseCurrency, targetCurrency, StringComparison.OrdinalIgnoreCase))
            return "The retained snapshots declare different ledger currencies.";
        if (evidence.Select(p => p.SecurityId).OfType<Guid>().Where(id => id != Guid.Empty).Distinct().Skip(1).Any())
            return "Retained accounting positions identify different securities for this symbol.";
        if (evidence.Select(p => p.QuantityUnit).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any()
            || evidence.Select(p => p.Multiplier).OfType<decimal>().Distinct().Skip(1).Any())
            return "Retained accounting positions have conflicting quantity units or multipliers.";
        if (evidence.Select(p => p.Currency).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
            return "Retained accounting positions have different monetary basis currencies.";
        return null;
    }
}
