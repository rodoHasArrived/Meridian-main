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
/// with no minimum, no financing, and the default next-bar fill timing. The temporary root is
/// deleted afterwards; nothing touches the operator's data root, ledger or Security Master.
/// </summary>
public static class NativeScenarioRunner
{
    public const string AdapterVersion = "1.0.0";
    private const string Source = "engine-scenario";

    public static async Task<EngineRunResult> RunAsync(EngineScenario scenario, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        var identity = new EngineIdentity(ExternalComponentCatalog.MeridianNative.Id,
            typeof(BacktestEngine).Assembly.GetName().Version?.ToString(), AdapterVersion);
        var unsupported = new List<string>(scenario.Validate());
        if (scenario.Instrument.Kind != ScenarioInstrumentKind.Equity)
            unsupported.Add($"Instrument kind {scenario.Instrument.Kind}: this adapter replays cash equities only.");
        if (scenario.Instrument.ContractMultiplier != 1m)
            unsupported.Add("Contract multipliers other than 1 need Security Master lot conventions; not passed by this adapter.");
        if (scenario.Orders.Any(o => o.Type != ScenarioOrderType.Market || o.Quantity != decimal.Truncate(o.Quantity)))
            unsupported.Add("This adapter submits whole-share market orders only.");
        if (!string.Equals(scenario.Instrument.Currency, "USD", StringComparison.OrdinalIgnoreCase))
            unsupported.Add("The native engine's legacy single account is USD-denominated.");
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
                FillTiming: FillTiming.NextBar)
            {
                ApplyStoredCorporateActions = false
            };

            var strategy = new ScheduledOrderStrategy(scenario);
            var result = await engine.RunAsync(request, strategy, ct: ct).ConfigureAwait(false);

            var barBySession = scenario.Bars.Select((bar, index) => (bar, index)).ToDictionary(p => p.bar.SessionDate, p => p.bar);
            var fills = new List<NormalizedFill>();
            foreach (var fill in result.Fills)
            {
                if (!strategy.SubmittedBarByOrder.TryGetValue(fill.OrderId, out var submittedBar))
                    return EngineRunResult.NotRun(identity, EngineRunStatus.Failed, [$"Fill {fill.FillId} belongs to no scheduled order."]);
                // Report the fill at the scenario's close time for the bar it filled on, so event time
                // is comparable with other engines instead of the storage layer's session-date stamp.
                var session = DateOnly.FromDateTime(fill.FilledAt.UtcDateTime);
                DateTimeOffset? eventTime = barBySession.TryGetValue(session, out var filledBar) ? filledBar.CloseTimeUtc : fill.FilledAt;
                fills.Add(new NormalizedFill(submittedBar,
                    fill.FilledQuantity > 0 ? ScenarioOrderSide.Buy : ScenarioOrderSide.Sell,
                    Math.Abs(fill.FilledQuantity), fill.FillPrice, fill.Commission,
                    scenario.Instrument.Currency.ToUpperInvariant(), eventTime, fill.FillId.ToString("N")));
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

            return new EngineRunResult(
                identity,
                EngineRunStatus.Completed,
                fills,
                new Dictionary<string, decimal>(StringComparer.Ordinal)
                {
                    [scenario.Instrument.Currency.ToUpperInvariant()] = last?.Cash ?? scenario.StartingCash
                },
                positions,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [EngineAssumptionKeys.FillConvention] = BarFillConventions.NextBarOpenCloseMidpoint,
                    [EngineAssumptionKeys.FeePerUnit] = CanonicalDecimal.Format(scenario.PerUnitCommission),
                    [EngineAssumptionKeys.SlippageBps] = "0",
                    [EngineAssumptionKeys.AccountType] = "cash",
                    [EngineAssumptionKeys.Currency] = scenario.Instrument.Currency.ToUpperInvariant(),
                    ["meridian.executionModel"] = nameof(ExecutionModel.BarMidpoint),
                    ["meridian.fillTiming"] = nameof(FillTiming.NextBar)
                },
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

        public Dictionary<Guid, int> SubmittedBarByOrder { get; } = [];

        public override string Name => "engine-scenario:" + scenario.ScenarioId;

        public override void OnBar(HistoricalBar bar, IBacktestContext ctx)
        {
            if (!bar.Symbol.Equals(scenario.Instrument.Symbol, StringComparison.OrdinalIgnoreCase))
                return;
            _barIndex++;
            foreach (var order in scenario.Orders.Where(o => o.BarIndex == _barIndex))
            {
                var quantity = (long)order.Quantity;
                var id = ctx.PlaceMarketOrder(scenario.Instrument.Symbol, order.Side == ScenarioOrderSide.Buy ? quantity : -quantity);
                SubmittedBarByOrder[id] = _barIndex;
            }
        }
    }
}
