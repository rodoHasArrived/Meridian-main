using System.Text.Json;
using Meridian.Backtesting.Engine;
using Meridian.Contracts.Domain.Enums;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Backtesting.Interop;

/// <summary>
/// Runs an <see cref="EngineScenario"/> on Meridian's own <see cref="BacktestEngine"/>, through the
/// same storage replay path a normal backtest uses: the scenario's bars are written as raw-price
/// JSONL to a private temporary data root, replayed with zero slippage, a per-share commission
/// with no minimum, no financing, and the default next-bar fill timing. Limit orders are placed as
/// good-til-cancelled with the requested <see cref="FillConservatism"/>, and the run declares the
/// matching <see cref="LimitFillConventions"/> value. An optional participation cap is passed as
/// <c>BacktestRequest.MaxParticipationRate</c> and declared as
/// <see cref="BarLiquidityConventions.NextBarParticipationCapRemainderExpires"/>. The temporary root is deleted afterwards;
/// nothing touches the operator's data root, ledger or Security Master.
/// </summary>
public static class NativeScenarioRunner
{
    public const string AdapterVersion = "1.4.0";
    private const string Source = "engine-scenario";

    /// <summary>The limit convention the native bar fill model implements for a conservatism setting.</summary>
    public static string LimitConventionFor(FillConservatism conservatism) => conservatism switch
    {
        FillConservatism.Conservative => LimitFillConventions.OpenAtOrThroughElseTradeThrough,
        FillConservatism.Optimistic => LimitFillConventions.TouchAtLimit,
        _ => throw new ArgumentOutOfRangeException(nameof(conservatism), conservatism, "Unknown fill conservatism.")
    };

    /// <summary>The stop-market convention the native bar fill model implements for a conservatism setting.</summary>
    public static string StopMarketConventionFor(FillConservatism conservatism) => conservatism switch
    {
        FillConservatism.Conservative => StopFillConventions.TouchAtStopGapAtOpen,
        FillConservatism.Optimistic => StopFillConventions.TouchTriggerBarMidpoint,
        _ => throw new ArgumentOutOfRangeException(nameof(conservatism), conservatism, "Unknown fill conservatism.")
    };

    /// <summary>The stop-limit convention the native bar fill model implements for a conservatism setting.</summary>
    public static string StopLimitConventionFor(FillConservatism conservatism) => conservatism switch
    {
        FillConservatism.Conservative => StopFillConventions.TouchTriggerWorstInLimitThenOpenOrTradeThrough,
        FillConservatism.Optimistic => StopFillConventions.TouchTriggerThenTouchAtLimit,
        _ => throw new ArgumentOutOfRangeException(nameof(conservatism), conservatism, "Unknown fill conservatism.")
    };

    public static Task<EngineRunResult> RunAsync(EngineScenario scenario, CancellationToken ct = default)
        => RunAsync(scenario, FillConservatism.Conservative, ct);

    public static Task<EngineRunResult> RunAsync(EngineScenario scenario, FillConservatism conservatism, CancellationToken ct = default)
        => RunAsync(scenario, conservatism, maxParticipationRate: 0m, ct);

    /// <param name="maxParticipationRate">
    /// Largest fraction of a bar's volume one order may fill, in [0, 1]; 0 (the default) leaves fills
    /// uncapped. A cap is supported for market-order scenarios only.
    /// </param>
    public static async Task<EngineRunResult> RunAsync(EngineScenario scenario, FillConservatism conservatism, decimal maxParticipationRate,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        var identity = new EngineIdentity(ExternalComponentCatalog.MeridianNative.Id,
            typeof(BacktestEngine).Assembly.GetName().Version?.ToString(), AdapterVersion);
        var unsupported = new List<string>(scenario.Validate());
        if (scenario.Instrument.Kind != ScenarioInstrumentKind.Equity)
            unsupported.Add($"Instrument kind {scenario.Instrument.Kind}: this adapter replays cash equities only.");
        if (scenario.Instrument.ContractMultiplier != 1m)
            unsupported.Add("Contract multipliers other than 1 need Security Master lot conventions; not passed by this adapter.");
        if (scenario.Orders.Any(o => o.Quantity != decimal.Truncate(o.Quantity)))
            unsupported.Add("This adapter submits whole-share orders only.");
        if (!string.Equals(scenario.Instrument.Currency, "USD", StringComparison.OrdinalIgnoreCase))
            unsupported.Add("The native engine's legacy single account is USD-denominated.");
        if (maxParticipationRate is < 0m or > 1m)
            unsupported.Add($"Participation rate {CanonicalDecimal.Format(maxParticipationRate)} is outside [0, 1].");
        else if (maxParticipationRate > 0m && scenario.Orders.Any(o => o.Type != ScenarioOrderType.Market))
            unsupported.Add("A participation cap is supported for market-order scenarios only; capped limit and stop fills are not characterised.");
        if (unsupported.Count == 0 && maxParticipationRate > 0m)
        {
            // A capped buy can fill in part, so a later full-size sell could exceed the holding. The
            // independent projection finds that before the engine runs; a cash account never sells short.
            var projection = ReferenceScenarioCalculator.Calculate(scenario, BarFillConventions.NextBarOpenCloseMidpoint,
                barLiquidityConvention: BarLiquidityConventions.NextBarParticipationCapRemainderExpires, participationRate: maxParticipationRate);
            if (projection.Status != EngineRunStatus.Completed)
                unsupported.AddRange(projection.Unsupported);
        }

        if (unsupported.Count > 0)
            return EngineRunResult.NotRun(identity, EngineRunStatus.Rejected, unsupported: unsupported);

        var dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-engine-scenario-{Guid.NewGuid():N}");
        try
        {
            await WriteBarsAsync(dataRoot, scenario, ct).ConfigureAwait(false);
            var engine = new BacktestEngine(NullLogger<BacktestEngine>.Instance,
                new StorageCatalogService(dataRoot, new StorageOptions()));
            var request = new BacktestRequest(
                From: scenario.Bars[0].SessionDate,
                To: scenario.Bars[^1].SessionDate,
                Symbols: [scenario.Instrument.Symbol],
                InitialCash: scenario.StartingCash,
                AnnualMarginRate: 0,
                AnnualShortRebateRate: 0,
                DataRoot: dataRoot,
                DefaultExecutionModel: ExecutionModel.BarMidpoint,
                SlippageBasisPoints: 0m,
                CommissionKind: scenario.PerUnitCommission == 0 ? BacktestCommissionKind.Free : BacktestCommissionKind.PerShare,
                CommissionRate: scenario.PerUnitCommission,
                CommissionMinimum: 0m,
                AdjustForCorporateActions: false,
                FillTiming: FillTiming.NextBar,
                FillConservatism: conservatism,
                MaxParticipationRate: maxParticipationRate)
            {
                ApplyStoredCorporateActions = false
            };

            var strategy = new ScheduledOrderStrategy(scenario);
            var result = await engine.RunAsync(request, strategy, ct: ct).ConfigureAwait(false);

            var barBySession = scenario.Bars.Select((bar, index) => (bar, index)).ToDictionary(p => p.bar.SessionDate, p => p.bar);
            var fills = new List<NormalizedFill>();
            foreach (var fill in result.Fills)
            {
                if (!strategy.SubmittedByOrder.TryGetValue(fill.OrderId, out var submitted))
                    return EngineRunResult.NotRun(identity, EngineRunStatus.Failed, [$"Fill {fill.FillId} belongs to no scheduled order."]);
                // Report the fill at the scenario's close time for the bar it filled on, so event time
                // is comparable with other engines instead of the storage layer's session-date stamp.
                var session = DateOnly.FromDateTime(fill.FilledAt.UtcDateTime);
                DateTimeOffset? eventTime = barBySession.TryGetValue(session, out var filledBar) ? filledBar.CloseTimeUtc : fill.FilledAt;
                fills.Add(new NormalizedFill(submitted.BarIndex,
                    fill.FilledQuantity > 0 ? ScenarioOrderSide.Buy : ScenarioOrderSide.Sell,
                    Math.Abs(fill.FilledQuantity), fill.FillPrice, fill.Commission,
                    scenario.Instrument.Currency.ToUpperInvariant(), eventTime, fill.FillId.ToString("N"), submitted.Order.Type, submitted.Order.LimitPrice, submitted.Order.StopPrice,
                    submitted.Order.TimeInForce));
            }

            var last = result.Snapshots.Count > 0 ? result.Snapshots[^1] : null;
            var positions = new Dictionary<string, decimal>(StringComparer.Ordinal);
            if (last is not null)
            {
                foreach (var (symbol, position) in last.Positions)
                {
                    if (position.Quantity != 0)
                        positions[symbol] = position.Quantity;
                }
            }

            var warnings = new List<string>();
            foreach (var order in scenario.Orders.Where(o => o.BarIndex == scenario.Bars.Count - 1))
                warnings.Add($"Order at bar {order.BarIndex} is on the last bar; next-bar timing leaves it unfilled.");
            foreach (var (orderId, submitted) in strategy.SubmittedByOrder)
            {
                if (submitted.BarIndex == scenario.Bars.Count - 1)
                    continue;
                var filled = result.Fills.Where(f => f.OrderId == orderId).Sum(f => Math.Abs(f.FilledQuantity));
                if (submitted.Order.Type == ScenarioOrderType.Market)
                {
                    if (filled < submitted.Order.Quantity)
                    {
                        var reason = maxParticipationRate > 0m
                            ? $"under the {CanonicalDecimal.Format(maxParticipationRate)} participation cap; the day order's remainder expired"
                            : "on its next bar; the engine filled no more of it";
                        warnings.Add($"Market {submitted.Order.Side.ToString().ToLowerInvariant()} at bar {submitted.BarIndex} filled "
                            + $"{CanonicalDecimal.Format(filled)} of {CanonicalDecimal.Format(submitted.Order.Quantity)} {reason}.");
                    }

                    continue;
                }

                if (filled < submitted.Order.Quantity)
                {
                    var outcome = submitted.Order.TimeInForce switch
                    {
                        ScenarioTimeInForce.Day => "before the day order expired",
                        ScenarioTimeInForce.ImmediateOrCancel => "on its one bar; the immediate-or-cancel remainder was cancelled",
                        _ => "before the scenario ended"
                    };
                    var prices = string.Join(", ", new[]
                    {
                        submitted.Order.StopPrice is { } stop ? "stop " + CanonicalDecimal.Format(stop) : null,
                        submitted.Order.LimitPrice is { } limit ? CanonicalDecimal.Format(limit) : null
                    }.Where(p => p is not null));
                    var label = submitted.Order.Type == ScenarioOrderType.Limit ? "Limit" : submitted.Order.Type.ToString();
                    warnings.Add($"{label} {submitted.Order.Side.ToString().ToLowerInvariant()} at bar {submitted.BarIndex} "
                        + $"({prices}) filled {CanonicalDecimal.Format(filled)} of "
                        + $"{CanonicalDecimal.Format(submitted.Order.Quantity)} {outcome}.");
                }
            }

            var assumptions = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [EngineAssumptionKeys.FillConvention] = BarFillConventions.NextBarOpenCloseMidpoint,
                [EngineAssumptionKeys.FeePerUnit] = CanonicalDecimal.Format(scenario.PerUnitCommission),
                [EngineAssumptionKeys.SlippageBps] = "0",
                [EngineAssumptionKeys.AccountType] = "cash",
                [EngineAssumptionKeys.Currency] = scenario.Instrument.Currency.ToUpperInvariant(),
                ["meridian.executionModel"] = nameof(ExecutionModel.BarMidpoint),
                ["meridian.fillTiming"] = nameof(FillTiming.NextBar)
            };
            if (scenario.HasLimitOrders)
            {
                assumptions[EngineAssumptionKeys.LimitFillConvention] = LimitConventionFor(conservatism);
                assumptions["meridian.fillConservatism"] = conservatism.ToString();
                if (scenario.Orders.Any(o => o.Type == ScenarioOrderType.Limit && o.TimeInForce == ScenarioTimeInForce.GoodTilCancelled))
                    assumptions["meridian.limitTimeInForce"] = nameof(TimeInForce.GoodTilCancelled);
            }

            if (scenario.HasStopMarketOrders)
                assumptions[EngineAssumptionKeys.StopMarketFillConvention] = StopMarketConventionFor(conservatism);
            if (scenario.HasStopLimitOrders)
                assumptions[EngineAssumptionKeys.StopLimitFillConvention] = StopLimitConventionFor(conservatism);
            if (scenario.HasStopMarketOrders || scenario.HasStopLimitOrders)
            {
                assumptions["meridian.fillConservatism"] = conservatism.ToString();
                if (scenario.Orders.Any(o => o.Type != ScenarioOrderType.Market && o.Type != ScenarioOrderType.Limit
                        && o.TimeInForce == ScenarioTimeInForce.GoodTilCancelled))
                    assumptions["meridian.stopTimeInForce"] = nameof(TimeInForce.GoodTilCancelled);
            }

            // Next-bar timing makes a day order signalled at session N's close work through session N+1
            // (the day-end sweep in BacktestEngine), and an immediate order take bar N+1 alone.
            if (scenario.HasDayOrders)
                assumptions[EngineAssumptionKeys.DayTimeInForceConvention] = TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission;
            if (scenario.HasImmediateOrCancelOrders)
                assumptions[EngineAssumptionKeys.ImmediateOrCancelConvention] = TimeInForceConventions.IocFirstBarAfterSubmissionThenCancel;
            if (scenario.HasDayOrders || scenario.HasImmediateOrCancelOrders)
                assumptions["meridian.fillConservatism"] = conservatism.ToString();

            if (maxParticipationRate > 0m)
            {
                assumptions[EngineAssumptionKeys.BarLiquidityConvention] = BarLiquidityConventions.NextBarParticipationCapRemainderExpires;
                assumptions[EngineAssumptionKeys.ParticipationRate] = CanonicalDecimal.Format(maxParticipationRate);
                assumptions["meridian.marketTimeInForce"] = nameof(TimeInForce.Day);
            }
            else if (scenario.HasOrdersAboveQuarterBarVolume)
            {
                assumptions[EngineAssumptionKeys.BarLiquidityConvention] = BarLiquidityConventions.Unlimited;
            }

            return new EngineRunResult(
                identity,
                EngineRunStatus.Completed,
                fills,
                new Dictionary<string, decimal>(StringComparer.Ordinal)
                {
                    [scenario.Instrument.Currency.ToUpperInvariant()] = last?.Cash ?? scenario.StartingCash
                },
                positions,
                assumptions,
                warnings,
                [],
                []);
        }
        finally
        {
            try
            {
                if (Directory.Exists(dataRoot))
                    Directory.Delete(dataRoot, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temporary directory is harmless; never mask the run outcome.
            }
        }
    }

    private static async Task WriteBarsAsync(string dataRoot, EngineScenario scenario, CancellationToken ct)
    {
        var symbol = scenario.Instrument.Symbol;
        var symbolDir = Path.Combine(dataRoot, symbol.ToUpperInvariant());
        Directory.CreateDirectory(symbolDir);
        var path = Path.Combine(symbolDir, $"{symbol}_bars_{scenario.Bars[0].SessionDate:yyyy-MM-dd}.jsonl");
        await using var writer = new StreamWriter(path);
        var sequence = 1L;
        foreach (var bar in scenario.Bars)
        {
            var historical = new HistoricalBar(symbol, bar.SessionDate, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume,
                Source, sequence, PriceBasis: HistoricalPriceBasis.Raw);
            var evt = MarketEvent.HistoricalBar(historical.ToTimestampUtc(), symbol, historical, Source, sequence++);
            await writer.WriteLineAsync(JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions).AsMemory(), ct)
                .ConfigureAwait(false);
        }
    }

    private sealed class ScheduledOrderStrategy(EngineScenario scenario) : BacktestStrategyBase
    {
        private int _barIndex = -1;

        public Dictionary<Guid, (int BarIndex, ScheduledOrder Order)> SubmittedByOrder { get; } = [];

        public override string Name => "engine-scenario:" + scenario.ScenarioId;

        public override void OnBar(HistoricalBar bar, IBacktestContext ctx)
        {
            if (!bar.Symbol.Equals(scenario.Instrument.Symbol, StringComparison.OrdinalIgnoreCase))
                return;
            _barIndex++;
            foreach (var order in scenario.Orders.Where(o => o.BarIndex == _barIndex))
            {
                var quantity = (long)order.Quantity;
                var signed = order.Side == ScenarioOrderSide.Buy ? quantity : -quantity;
                var timeInForce = order.TimeInForce switch
                {
                    ScenarioTimeInForce.Day => TimeInForce.Day,
                    ScenarioTimeInForce.ImmediateOrCancel => TimeInForce.ImmediateOrCancel,
                    _ => TimeInForce.GoodTilCancelled
                };
                var id = order.Type switch
                {
                    ScenarioOrderType.Market => ctx.PlaceMarketOrder(scenario.Instrument.Symbol, signed),
                    ScenarioOrderType.Limit => ctx.PlaceOrder(new OrderRequest(scenario.Instrument.Symbol, signed, OrderType.Limit,
                        LimitPrice: order.LimitPrice, TimeInForce: timeInForce)),
                    ScenarioOrderType.StopMarket => ctx.PlaceOrder(new OrderRequest(scenario.Instrument.Symbol, signed, OrderType.StopMarket,
                        StopPrice: order.StopPrice, TimeInForce: timeInForce)),
                    ScenarioOrderType.StopLimit => ctx.PlaceOrder(new OrderRequest(scenario.Instrument.Symbol, signed, OrderType.StopLimit,
                        LimitPrice: order.LimitPrice, StopPrice: order.StopPrice, TimeInForce: timeInForce)),
                    _ => throw new InvalidOperationException($"Unsupported scenario order type {order.Type}.")
                };
                SubmittedByOrder[id] = (_barIndex, order);
            }
        }
    }
}
