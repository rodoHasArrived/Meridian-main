using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.PreferredLiquidity;

namespace Meridian.Backtesting.Research;

/// <summary>A named parameter set compared by <see cref="PreferredLadderStudy"/>.</summary>
public sealed record PreferredLadderVariant(string Name, PreferredLiquidityHarvestingParameters Parameters);

/// <summary>
/// One variant's result. Price, income and cost components are separated, and
/// <see cref="Reconciles"/> states whether ending equity equals starting equity plus price
/// results and income exactly.
/// </summary>
public sealed record PreferredLadderStudyRow(
    string Name,
    string StrategyVersion,
    PreferredLiquidityHarvestingParameters Parameters,
    decimal InitialEquity,
    decimal FinalEquity,
    decimal TotalReturn,
    decimal MaxDrawdownPercent,
    LadderAttribution Attribution,
    decimal DividendIncome,
    decimal CashInterest,
    int Fills,
    int Pauses,
    int UnavailableSessions)
{
    /// <summary>Ending equity minus starting equity, price results and income; zero when reconciled.</summary>
    public decimal ReconciliationDifference =>
        FinalEquity - InitialEquity - Attribution.PriceResult - DividendIncome - CashInterest;

    /// <summary>True when every amount is accounted for exactly once.</summary>
    public bool Reconciles => ReconciliationDifference == 0m;
}

/// <summary>
/// Runs ladder variants on one identical <see cref="BacktestRequest"/> — same data, dividends,
/// commission, participation cap and account rules — so their economic rules can be compared
/// against each other and against holding cash or only the core position.
/// </summary>
/// <remarks>
/// For chronological holdouts, pass a factory that builds
/// <see cref="PreferredLiquidityHarvestingStrategy"/> from a parameter set to
/// <see cref="WalkForward.WalkForwardService"/>; this study does not split the period itself.
/// </remarks>
public static class PreferredLadderStudy
{
    /// <summary>
    /// Cash only, core position only, and the ladder anchored on the prior close, the required
    /// yield and the relative value, each derived from <paramref name="baseParameters"/>.
    /// </summary>
    public static IReadOnlyList<PreferredLadderVariant> StandardVariants(PreferredLiquidityHarvestingParameters baseParameters)
    {
        ArgumentNullException.ThrowIfNull(baseParameters);
        return
        [
            new("cash", baseParameters with { CoreBudget = 0m, TradingBudget = 0m }),
            new("core-only", baseParameters with { TradingBudget = 0m }),
            new("ladder-prior-close", baseParameters with { ReferencePrice = LadderReferencePrice.PriorClose }),
            new("ladder-required-yield", baseParameters with { ReferencePrice = LadderReferencePrice.RequiredYield }),
            new("ladder-relative-value", baseParameters with { ReferencePrice = LadderReferencePrice.RelativeValue })
        ];
    }

    /// <summary>Runs each variant in order on <paramref name="request"/> and returns one row per variant.</summary>
    public static async Task<IReadOnlyList<PreferredLadderStudyRow>> RunAsync(
        BacktestEngine engine,
        BacktestRequest request,
        IReadOnlyList<PreferredLadderVariant> variants,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(variants);

        var rows = new List<PreferredLadderStudyRow>(variants.Count);
        foreach (var variant in variants)
        {
            ct.ThrowIfCancellationRequested();
            var strategy = new PreferredLiquidityHarvestingStrategy(variant.Parameters);
            var result = await engine.RunAsync(request, strategy, ct: ct).ConfigureAwait(false);

            var dividends = result.CashFlows.OfType<DividendCashFlow>().Sum(static flow => flow.Amount)
                + result.CashFlows.OfType<AssetEventCashFlow>()
                    .Where(static flow => flow.EventType == AssetEventType.Dividend)
                    .Sum(static flow => flow.Amount);
            var interest = result.CashFlows.OfType<CashInterestCashFlow>().Sum(static flow => flow.Amount);

            rows.Add(new PreferredLadderStudyRow(
                variant.Name,
                PreferredLiquidityHarvestingStrategy.Version,
                variant.Parameters,
                request.ResolveAccounts().Sum(static account => account.InitialCash),
                result.Metrics.FinalEquity,
                result.Metrics.TotalReturn,
                result.Metrics.MaxDrawdownPercent,
                strategy.Attribute(strategy.LastClose ?? 0m),
                dividends,
                interest,
                result.Fills.Count,
                strategy.Journal.Count(static decision => decision.Action == LadderAction.Paused),
                strategy.Journal.Count(static decision => decision.Action == LadderAction.Unavailable)));
        }

        return rows;
    }
}
