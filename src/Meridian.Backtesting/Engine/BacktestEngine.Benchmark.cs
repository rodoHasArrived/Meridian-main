using System.Globalization;
using Meridian.Backtesting.Metrics;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.Lifecycle;

namespace Meridian.Backtesting.Engine;

public sealed partial class BacktestEngine
{
    /// <summary>Normalized benchmark symbol, or null when the request names none.</summary>
    internal static string? NormalizeBenchmarkSymbol(string? symbol) =>
        string.IsNullOrWhiteSpace(symbol) ? null : symbol.Trim().ToUpperInvariant();

    /// <summary>
    /// How the run itself accounts for corporate actions, so the benchmark can be put on the same
    /// basis as the strategy's equity.
    /// </summary>
    /// <param name="RawCanonical">The run replays raw prices with canonical Security Master events.</param>
    /// <param name="PortfolioActionAccounting">The run applies stored or explicit asset events to positions and cash.</param>
    /// <param name="ResolvedAssetEvents">The asset events the run resolved for its universe.</param>
    /// <param name="CanonicalActions">The canonical actions the run prepared, in canonical mode.</param>
    /// <param name="Universe">The replayed universe.</param>
    /// <param name="StoredActionSource">The stored-action source the run used, when any.</param>
    /// <param name="CanonicalQueries">The corporate-action queries canonical mode used, when any.</param>
    private sealed record BenchmarkActionBasis(
        bool RawCanonical,
        bool PortfolioActionAccounting,
        IReadOnlyList<AssetEvent>? ResolvedAssetEvents,
        CanonicalBacktestActions? CanonicalActions,
        IReadOnlySet<string> Universe,
        IBacktestAssetEventSource? StoredActionSource,
        ISecurityCorporateActionsQueryService? CanonicalQueries)
    {
        public bool AccountsActionsThroughPositions => RawCanonical || PortfolioActionAccounting;
    }

    /// <summary>
    /// Measures the strategy against <see cref="BacktestRequest.BenchmarkSymbol"/>. The benchmark's
    /// daily bars are read through the same stream builder as the replay: the same data root, bar
    /// sources and, for a run bound to a research working set, only partitions that set sealed. The
    /// price treatment follows the run's own corporate-action mode (see
    /// <see cref="BenchmarkPriceTreatments"/>), and the bars are screened for split-sized moves that
    /// no applied action explains. The read does not enter the run's input coverage. Returns null
    /// when no benchmark is named; a benchmark that cannot be measured is reported as unavailable,
    /// never as numbers, and never fails the run.
    /// </summary>
    private async Task<BenchmarkRelativeMetrics?> ComputeBenchmarkRelativeAsync(
        BacktestRequest request,
        IReadOnlyList<PortfolioSnapshot> snapshots,
        BenchmarkActionBasis basis,
        CancellationToken ct)
    {
        if (NormalizeBenchmarkSymbol(request.BenchmarkSymbol) is not { } symbol)
            return null;

        // Bars are back-adjusted by the service only when the run's own bars are; a run that
        // accounts for actions through positions reads raw bars and restates them with its events.
        var throughPositions = basis.AccountsActionsThroughPositions;
        var adjustedByService = !throughPositions
            && request.CorporateActionMode == BacktestCorporateActionMode.Legacy
            && request.AdjustForCorporateActions
            && corporateActionAdjustment is not null;
        var treatment = throughPositions ? BenchmarkPriceTreatments.RawWithRunActions
            : adjustedByService ? BenchmarkPriceTreatments.AdjustedBars
            : BenchmarkPriceTreatments.RawPriceOnly;

        BenchmarkRelativeMetrics Unavailable(string reason, string? priceBasis = null) =>
            BenchmarkRelativeMetrics.Unavailable(symbol, reason, request.RiskFreeRate, priceBasis: priceBasis)
                with
            { PriceTreatment = treatment };

        if (snapshots.Count == 0)
        {
            return BenchmarkRelativeMetricsCalculator.Compute(symbol, snapshots, new Dictionary<DateOnly, decimal>(),
                request.RiskFreeRate, riskFreeRateSeries: request.RiskFreeRateSeries) with
            { PriceTreatment = treatment };
        }

        var bars = new List<(DateOnly Date, HistoricalBar Bar)>();
        HistoricalPriceBasis? priceBasis = null;
        IReadOnlyList<AssetEvent> actions = [];
        try
        {
            if (throughPositions)
                actions = await ResolveBenchmarkActionsAsync(symbol, request, basis, ct).ConfigureAwait(false);

            IReadOnlyList<ResearchWorkingSetEntry>? verifiedPartitions = null;
            if (request.ResearchWorkingSetId is { } workingSetId)
            {
                var decision = await FileResearchWorkingSetStore
                    .CheckReplayAsync(request.DataRoot, workingSetId, [symbol], request.From, request.To, ct: ct)
                    .ConfigureAwait(false);
                if (!decision.Permitted)
                    return Unavailable($"The research working set does not permit reading the benchmark: {decision.Reason}");
                verifiedPartitions = decision.VerifiedPartitions;
            }

            var benchmarkRequest = request with
            {
                Symbols = [symbol],
                CorporateActionMode = BacktestCorporateActionMode.Legacy,
                AdjustForCorporateActions = adjustedByService
            };
            var streams = await BuildSymbolStreamsAsync([symbol], benchmarkRequest, ct, verifiedPartitions: verifiedPartitions)
                .ConfigureAwait(false);
            foreach (var stream in streams)
            {
                await foreach (var evt in stream.WithCancellation(ct).ConfigureAwait(false))
                {
                    if (evt.Payload is not HistoricalBar bar)
                        continue;
                    // The run's data cutoff applies to its benchmark too, so a repeated run reads the same bars.
                    if (request.DataReceivedThroughUtc is { } receivedThrough && evt.ReceivedAtUtc > receivedThrough)
                        continue;
                    if (priceBasis is { } observed && observed != bar.PriceBasis)
                        return Unavailable($"The {symbol} bars mix {observed} and {bar.PriceBasis} price bases.", observed.ToString());

                    priceBasis = bar.PriceBasis;
                    // Day-end snapshots use the event's UTC date, as the replay clock does.
                    bars.Add((DateOnly.FromDateTime(evt.Timestamp.UtcDateTime), bar));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Benchmark {BenchmarkSymbol} could not be read; benchmark metrics are unavailable", symbol);
            return Unavailable($"The benchmark data could not be read: {ex.Message}", priceBasis?.ToString());
        }

        var basisLabel = priceBasis?.ToString();
        bars.Sort(static (left, right) => left.Bar.SessionDate.CompareTo(right.Bar.SessionDate));

        // Restating already adjusted bars with the run's events would count each action twice.
        if (actions.Count > 0 && priceBasis is not null and not HistoricalPriceBasis.Raw)
        {
            return Unavailable(
                $"The run accounts for {symbol}'s corporate actions through positions, but its bars are {priceBasis} rather than raw, so they cannot be restated without counting the actions twice.",
                basisLabel);
        }

        // A split the treatment does not account for would be measured as a benchmark loss.
        var splitDetector = new UnexplainedSplitDetector(actions, static _ => true);
        foreach (var (_, bar) in bars)
            splitDetector.Observe(symbol, bar);
        if (splitDetector.Moves is { Count: > 0 } moves)
        {
            var move = moves[0];
            logger.LogWarning(
                "Benchmark {BenchmarkSymbol} has {MoveCount} split-sized overnight price move(s) that no applied corporate action explains; first on {Session}",
                symbol, moves.Count, move.Session);
            return Unavailable(
                $"The {symbol} bars move by a split-sized ratio ({move.SplitRatio.ToString("0.####", CultureInfo.InvariantCulture)}:1) between {Format(move.PreviousSession)} and {Format(move.Session)} that no corporate action applied to the benchmark explains ({treatment}); {moves.Count} such move(s) in all. Benchmark metrics would measure the split as a return.",
                basisLabel);
        }

        if (!TryBuildBenchmarkLevels(bars, actions, out var levels, out var restateFailure))
            return Unavailable(restateFailure!, basisLabel);

        var metrics = BenchmarkRelativeMetricsCalculator.Compute(symbol, snapshots, levels, request.RiskFreeRate, basisLabel,
            riskFreeRateSeries: request.RiskFreeRateSeries) with
        { PriceTreatment = treatment };
        logger.LogInformation(
            "Benchmark {BenchmarkSymbol}: {BenchmarkStatus} over {AlignedObservations} aligned observation(s) with {PriceTreatment} pricing and {ActionCount} applied action(s)",
            symbol, metrics.Status, metrics.AlignedObservations, treatment, actions.Count);
        return metrics;
    }

    /// <summary>
    /// The benchmark's corporate actions on the basis the run uses for its own positions: canonical
    /// events in canonical mode, otherwise the run's stored, populated or explicit asset events.
    /// A benchmark outside the universe is looked up from the same source the run used.
    /// </summary>
    private async Task<IReadOnlyList<AssetEvent>> ResolveBenchmarkActionsAsync(
        string symbol,
        BacktestRequest request,
        BenchmarkActionBasis basis,
        CancellationToken ct)
    {
        bool ForBenchmark(AssetEvent action) => string.Equals(action.Symbol, symbol, StringComparison.OrdinalIgnoreCase);

        if (basis.RawCanonical)
        {
            if (basis.Universe.Contains(symbol) && basis.CanonicalActions is { } runActions)
                return runActions.PriceEffects().Where(ForBenchmark).ToArray();

            var prepared = await CanonicalBacktestActions.PrepareAsync(
                request, new HashSet<string>([symbol], StringComparer.OrdinalIgnoreCase),
                _securityIdentity ?? basis.CanonicalQueries as ISecurityIdentityQueryService, basis.CanonicalQueries, ct)
                .ConfigureAwait(false);
            return prepared.PriceEffects().Where(ForBenchmark).ToArray();
        }

        SecurityMasterBacktestAssetEventSource.RequireBenchmarkCoverage(basis.ResolvedAssetEvents, symbol);
        var resolved = (basis.ResolvedAssetEvents ?? []).Where(ForBenchmark).ToArray();
        if (basis.Universe.Contains(symbol))
            return resolved;

        if (basis.StoredActionSource is { } stored)
        {
            // The request already carries the universe's stored events merged with its explicit ones.
            var (storedEvents, changes) = await StoredAssetEvents.LoadAsync(stored, [symbol], request.From, request.To, ct).ConfigureAwait(false);
            if (changes.Count > 0)
                throw new InvalidOperationException($"Cannot verify the historical ticker for benchmark {symbol}.");
            SecurityMasterBacktestAssetEventSource.RequireBenchmarkCoverage(storedEvents, symbol);
            return SecurityMasterBacktestAssetEventSource.Merge(storedEvents.Where(ForBenchmark).ToArray(), resolved);
        }

        if (request.AssetEvents is null && request.PopulateAssetEventsFromSecurityMaster)
        {
            var changes = new List<string>();
            var populated = await ResolveAssetEventsAsync(request, [symbol], changes, ct).ConfigureAwait(false);
            if (changes.Count > 0)
                throw new InvalidOperationException($"Cannot verify the historical ticker for benchmark {symbol}.");
            SecurityMasterBacktestAssetEventSource.RequireBenchmarkCoverage(populated, symbol);
            return (populated ?? []).Where(ForBenchmark).ToArray();
        }

        return resolved;
    }

    /// <summary>
    /// The benchmark level on each bar date. Without actions it is the close. With actions it is
    /// the value of one opening share: splits change the share count first, then each distribution
    /// is paid per current share and reinvested at that session's close, so the level is a total
    /// return on the same basis as equity that receives the distributions.
    /// </summary>
    internal static bool TryBuildBenchmarkLevels(
        IReadOnlyList<(DateOnly Date, HistoricalBar Bar)> bars,
        IReadOnlyList<AssetEvent> actions,
        out Dictionary<DateOnly, decimal> levels,
        out string? failure)
    {
        levels = new Dictionary<DateOnly, decimal>();
        failure = null;
        if (actions.Count == 0)
        {
            foreach (var (date, bar) in bars)
                levels[date] = bar.Close;
            return true;
        }

        decimal? level = null;
        DateOnly? previousSession = null;
        var previousClose = 0m;
        try
        {
            foreach (var (date, bar) in bars)
            {
                if (level is not { } current || previousSession is not { } after)
                {
                    level = bar.Close;
                }
                else if (previousClose > 0m && bar.Close > 0m)
                {
                    var shares = 1m;
                    var cash = 0m;
                    foreach (var action in actions
                        .Where(action => DateOnly.FromDateTime(action.EffectiveAt.UtcDateTime) is var effective
                            && effective > after && effective <= bar.SessionDate)
                        .OrderBy(static action => action.EffectiveAt.UtcDateTime.Date)
                        .ThenBy(static action => action.HasPositionTransformation ? 0 : 1))
                    {
                        if (action.EventType == AssetEventType.Fee)
                            continue;

                        var restatable = action.EventType is AssetEventType.Split or AssetEventType.ReverseSplit
                            or AssetEventType.Dividend or AssetEventType.Coupon or AssetEventType.Payment
                            or AssetEventType.CashDistribution or AssetEventType.ReturnOfCapital;
                        if (!restatable || action.PositionFactor <= 0m
                            || !string.Equals(action.DestinationSymbol, action.Symbol, StringComparison.OrdinalIgnoreCase))
                        {
                            failure = $"The benchmark has a {action.EventType} action on {Format(DateOnly.FromDateTime(action.EffectiveAt.UtcDateTime))} whose price effect cannot be restated as a benchmark return.";
                            return false;
                        }

                        shares *= action.PositionFactor;
                        cash += shares * action.CashPerShare;
                    }

                    level = current * (shares * bar.Close + cash) / previousClose;
                }
                else
                {
                    // A nonpositive close has no defined return; the calculator reports it.
                    level = bar.Close;
                }

                levels[date] = level.Value;
                previousSession = bar.SessionDate;
                previousClose = bar.Close;
            }
        }
        catch (OverflowException)
        {
            failure = "The benchmark's restated levels exceed the numeric range.";
            return false;
        }

        return true;
    }

    private static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
