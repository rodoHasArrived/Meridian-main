using Meridian.Execution.Services;

namespace Meridian.Strategies.Services;

/// <summary>
/// Implements <see cref="IAggregatePortfolioService"/> by querying the live
/// <see cref="PortfolioRegistry"/> for all active paper/live strategy runs.
/// </summary>
public sealed class AggregatePortfolioService : IAggregatePortfolioService
{
    private readonly PortfolioRegistry _registry;

    public AggregatePortfolioService(PortfolioRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    /// <inheritdoc />
    public IReadOnlyList<AggregatedPosition> GetAggregatedPositions(IReadOnlyList<string>? runIds = null)
    {
        var all = _registry.GetAll();

        // Optionally filter to the requested run IDs.
        var entries = runIds is { Count: > 0 }
            ? all.Where(kv => runIds.Contains(kv.Key, StringComparer.OrdinalIgnoreCase))
            : all;

        // Accumulate per-symbol contributions.
        var symbolMap = new Dictionary<string, List<RunPositionContribution>>(
            StringComparer.OrdinalIgnoreCase);
        var symbolCostBasis = new Dictionary<string, (decimal totalQty, decimal totalWeightedCost, decimal totalUnrealised)>(
            StringComparer.OrdinalIgnoreCase);

        // The registry is keyed by run id, but several runs can share one portfolio
        // instance (the workstation host state is registered for the host and again for
        // each run that trades it). Counting that instance once per key would multiply
        // every position and, through the exposure snapshot, invent risk that does not exist.
        //
        // A shared instance is one book, so the run id labelling it is only meaningful when
        // the position carries no owner of its own. Ordering the registry first makes that
        // fallback label deterministic rather than dependent on dictionary enumeration
        // order; fills that carried a fund are split out by owner below.
        var seenPortfolios = new HashSet<Meridian.Execution.Models.IMultiAccountPortfolioState>(
            ReferenceEqualityComparer.Instance);
        foreach (var (runId, portfolio) in entries.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
        {
            if (!seenPortfolios.Add(portfolio))
            {
                continue;
            }

            foreach (var account in portfolio.Accounts)
            {
                foreach (var (symbol, pos) in account.Positions)
                {
                    if (!symbolMap.TryGetValue(symbol, out var list))
                    {
                        list = [];
                        symbolMap[symbol] = list;
                    }

                    // Split the position by the fund that actually owns each part. Fills
                    // through a shared execution account all land under one account id, so
                    // without this the contribution names a book rather than an owner —
                    // and every consumer that scopes or nets by fund is guessing.
                    foreach (var contribution in SplitByOwner(runId, account.AccountId, pos, portfolio.CostBasisCurrency))
                    {
                        list.Add(contribution);
                    }

                    if (!symbolCostBasis.TryGetValue(symbol, out var agg))
                        agg = (0m, 0m, 0m);

                    // Unrounded, for the same reason the contributions are: a fractional
                    // holding must not report a whole-share total that disagrees with the
                    // per-fund split feeding the exposure rails.
                    symbolCostBasis[symbol] = (
                        agg.totalQty + pos.ExactQuantity,
                        agg.totalWeightedCost + pos.ExactQuantity * pos.AverageCostBasis,
                        agg.totalUnrealised + pos.UnrealizedPnl);
                }
            }
        }

        return symbolMap.Select(kv =>
        {
            var symbol = kv.Key;
            var contributions = kv.Value;
            var (totalQty, totalWeightedCost, totalUnrealised) = symbolCostBasis[symbol];
            var longQty = contributions.Where(static c => c.Quantity > 0).Sum(static c => c.Quantity);
            var shortQty = contributions.Where(static c => c.Quantity < 0).Sum(static c => Math.Abs(c.Quantity));
            var wac = totalQty != 0m ? totalWeightedCost / totalQty : 0m;

            return new AggregatedPosition(
                Symbol: symbol,
                TotalQuantity: totalQty,
                LongQuantity: longQty,
                ShortQuantity: shortQty,
                WeightedAverageCost: wac,
                TotalUnrealisedPnl: totalUnrealised,
                Contributions: contributions);
        }).ToArray();
    }

    /// <inheritdoc />
    [Obsolete("Use the account-authorized GET /api/portfolio/exposure route for portfolio exposure.")]
    public CrossStrategyExposureReport GetCrossStrategyExposure()
    {
        var positions = GetAggregatedPositions();

        var longExposure = positions.Sum(static p => p.LongQuantity * p.WeightedAverageCost);
        var shortExposure = positions.Sum(static p => p.ShortQuantity * p.WeightedAverageCost);
        var grossExposure = longExposure + shortExposure;
        var netExposure = longExposure - shortExposure;

        var top5 = positions
            .OrderByDescending(static p => (p.LongQuantity + p.ShortQuantity) * p.WeightedAverageCost)
            .Take(5)
            .Select(static p => p.Symbol)
            .ToArray();

        return new CrossStrategyExposureReport(
            GrossExposure: grossExposure,
            NetExposure: netExposure,
            Top5Concentrations: top5,
            AsOf: DateTimeOffset.UtcNow);
    }

    /// <inheritdoc />
    [Obsolete("Use the account-authorized GET /api/portfolio/symbols/{symbol}/exposure route for per-symbol exposure.")]
    public NetSymbolPosition GetNetPositionForSymbol(string symbol)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);

        var all = _registry.GetAll();
        decimal net = 0m;
        decimal gross = 0m;

        // Same reference deduplication the aggregate read uses: the host portfolio is
        // registered under its own key and again under every active run id, so counting it
        // once per key would report a single position two or three times over.
        var seenPortfolios = new HashSet<Meridian.Execution.Models.IMultiAccountPortfolioState>(
            ReferenceEqualityComparer.Instance);
        foreach (var portfolio in all.Values)
        {
            if (!seenPortfolios.Add(portfolio))
            {
                continue;
            }

            foreach (var account in portfolio.Accounts)
            {
                if (account.Positions.TryGetValue(symbol, out var pos))
                {
                    net += pos.Quantity;
                    gross += Math.Abs(pos.Quantity);
                }
            }
        }

        return new NetSymbolPosition(symbol, net, gross);
    }

    /// <summary>
    /// Projects one account position into per-owning-fund contributions. Quantity attributed
    /// to a fund is emitted under that fund's account id; whatever is left over — legacy
    /// fills, paper runs, anything placed without a fund scope — stays under the account's
    /// own id and remains unattributable, which downstream scoping treats accordingly.
    /// </summary>
    private static IEnumerable<RunPositionContribution> SplitByOwner(
        string runId,
        string accountId,
        Meridian.Execution.Sdk.IPosition position,
        string? costBasisCurrency)
    {
        var owners = position.OwnerQuantities;
        var multiplier = position.ContractMultiplier;
        var quotation = position.MarkQuotation;
        if (owners.Count == 0)
        {
            yield return new RunPositionContribution(
                runId, accountId, position.ExactQuantity, position.AverageCostBasis, position.UnrealizedPnl, multiplier, quotation)
            { CostBasisCurrency = costBasisCurrency };
            yield break;
        }

        var attributed = 0m;
        foreach (var (owner, quantity) in owners)
        {
            if (quantity == 0m)
            {
                continue;
            }

            attributed += quantity;
            yield return new RunPositionContribution(
                runId,
                owner,
                quantity,
                position.AverageCostBasis,
                // Unrealised P&L splits pro rata on attributed quantity; it is a display
                // figure here, while quantity is what every risk projection reads.
                position.ExactQuantity == 0m ? 0m : position.UnrealizedPnl * (quantity / position.ExactQuantity),
                multiplier,
                quotation)
            { CostBasisCurrency = costBasisCurrency };
        }

        // Against the unrounded aggregate: a rounded one turns a fractional holding into a
        // phantom opposing contribution, which reads as zero net and double gross.
        var residual = position.ExactQuantity - attributed;
        if (residual != 0m)
        {
            yield return new RunPositionContribution(
                runId,
                accountId,
                residual,
                position.AverageCostBasis,
                position.ExactQuantity == 0m ? 0m : position.UnrealizedPnl * (residual / position.ExactQuantity),
                multiplier,
                quotation)
            { CostBasisCurrency = costBasisCurrency };
        }
    }
}
