using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Meridian.Backtesting.Interop;

/// <summary>Where to find the Python environment that has NautilusTrader installed.</summary>
public sealed record NautilusWorkerOptions
{
    /// <summary>The NautilusTrader release the worker and its tests were validated against.</summary>
    public const string SupportedEngineVersion = "1.231.0";

    /// <summary>Environment variable that names the Python interpreter, for CLI and test discovery.</summary>
    public const string PythonEnvironmentVariable = "MERIDIAN_NAUTILUS_PYTHON";

    /// <summary>Python interpreter with <c>nautilus_trader</c> installed: an absolute path or a name on PATH.</summary>
    public string PythonExecutable { get; init; } = "python3";

    /// <summary>Path to <c>tools/interop/nautilus_worker.py</c>.</summary>
    public required string WorkerScriptPath { get; init; }

    /// <summary>Longest a single worker run may take before it is stopped.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// When false (the default) any engine version other than <see cref="SupportedEngineVersion"/>
    /// makes the engine unavailable. When true the run proceeds and carries a warning; the
    /// version is always recorded in the result and manifest.
    /// </summary>
    public bool AllowUntestedEngineVersion { get; init; }
}

/// <summary>Whether an external engine can be used right now, and why not.</summary>
public sealed record EngineAvailability(
    ExternalComponentDescriptor Component,
    bool IsAvailable,
    string? EngineVersion,
    string Detail);

/// <summary>
/// Runs an <see cref="EngineScenario"/> on NautilusTrader through the isolated Python worker
/// (<c>tools/interop/nautilus_worker.py</c>). NautilusTrader is never loaded into the Meridian
/// process; each run is one short-lived worker that receives the scenario and returns a result
/// document. Every failure mode returns an explicit <see cref="EngineRunResult"/> status rather
/// than throwing, except caller cancellation, which propagates.
/// </summary>
public sealed class NautilusWorkerClient
{
    public const string AdapterVersion = "1.4.0";
    private const string RequestSchema = "meridian.engine-run-request/v1";
    private const string ResultSchema = "meridian.engine-run-result/v1";

    private readonly NautilusWorkerOptions _options;
    private readonly IWorkerProcessRunner _runner;
    private EngineAvailability? _probe;

    public NautilusWorkerClient(NautilusWorkerOptions options, IWorkerProcessRunner? runner = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _runner = runner ?? new ContainedWorkerProcessRunner();
    }

    private EngineIdentity Identity(string? version) => new(ExternalComponentCatalog.NautilusTrader.Id, version, AdapterVersion);

    /// <summary>
    /// Scenario features this adapter cannot pass to NautilusTrader faithfully. Checked before any
    /// process starts, so an unsupported request is rejected rather than approximated.
    /// </summary>
    public static IReadOnlyList<string> UnsupportedFeatures(EngineScenario scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        var unsupported = new List<string>(scenario.Validate());
        if (scenario.Instrument.Kind != ScenarioInstrumentKind.Equity)
            unsupported.Add($"Instrument kind {scenario.Instrument.Kind}: the worker models cash equities only.");
        if (scenario.Instrument.ContractMultiplier != 1m)
            unsupported.Add("Contract multipliers other than 1 are not passed to the worker.");
        if (scenario.HasDayOrders && InferBarSpec(scenario) != "1-DAY")
        {
            unsupported.Add("Day orders need one bar per session; on intraday bars the adapter cannot tell where a session ends, "
                + "and NautilusTrader's simulated venue does not expire day orders itself.");
        }

        foreach (var order in scenario.Orders)
        {
            if (order.Type == ScenarioOrderType.StopLimit)
            {
                unsupported.Add($"Order at bar {order.BarIndex}: StopLimit orders are not run on NautilusTrader; its 1.231.0 bar fills for "
                    + "stop-limit orders were observed outside the bar's traded range and are not characterised.");
            }
            else if (order.Type is not (ScenarioOrderType.Market or ScenarioOrderType.Limit or ScenarioOrderType.StopMarket))
            {
                unsupported.Add($"Order at bar {order.BarIndex}: {order.Type} orders are not supported by the worker.");
            }
            if (order.Quantity != decimal.Truncate(order.Quantity))
                unsupported.Add($"Order at bar {order.BarIndex}: fractional quantity {CanonicalDecimal.Format(order.Quantity)}; whole shares only.");
            if (order.Type is (ScenarioOrderType.Limit or ScenarioOrderType.StopMarket) && order.BarIndex >= 0 && order.BarIndex < scenario.Bars.Count
                && scenario.Bars.Skip(order.BarIndex).Any(b => order.Quantity > BarLiquidityConventions.QuarterPrintSizes(Math.Max(b.Volume, 0)).Quarter))
            {
                unsupported.Add($"Order at bar {order.BarIndex}: a {order.Type} order of {CanonicalDecimal.Format(order.Quantity)} is larger than a quarter "
                    + "of a bar's volume; NautilusTrader's split fills for such orders are not characterised.");
            }
        }

        return unsupported;
    }

    /// <summary>Checks that Python, the worker and a supported NautilusTrader version are present.</summary>
    public async Task<EngineAvailability> ProbeAsync(CancellationToken ct = default)
    {
        if (_probe is not null)
            return _probe;

        var component = ExternalComponentCatalog.NautilusTrader;
        if (!File.Exists(_options.WorkerScriptPath))
            return new EngineAvailability(component, false, null, $"Worker script not found at '{_options.WorkerScriptPath}'.");
        var python = ResolveExecutable(_options.PythonExecutable);
        if (python is null)
        {
            return new EngineAvailability(component, false, null,
                $"Python interpreter '{_options.PythonExecutable}' was not found. Set {NautilusWorkerOptions.PythonEnvironmentVariable} to a Python with nautilus_trader=={NautilusWorkerOptions.SupportedEngineVersion} installed.");
        }

        var outcome = await _runner.RunAsync(python, ["-I", _options.WorkerScriptPath, "--probe"], string.Empty,
            TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        var availability = InterpretProbe(component, outcome);
        if (availability.IsAvailable || availability.EngineVersion is not null)
            _probe = availability;
        return availability;
    }

    private EngineAvailability InterpretProbe(ExternalComponentDescriptor component, WorkerProcessOutcome outcome)
    {
        if (!outcome.Started)
            return new EngineAvailability(component, false, null, $"Python could not start: {outcome.StartError}");
        if (outcome.TimedOut)
            return new EngineAvailability(component, false, null, "The worker did not answer its probe within 60 seconds.");
        if (!TryParseDocument(outcome.Stdout, out var document, out var parseError))
            return new EngineAvailability(component, false, null, $"The worker probe returned no result document ({parseError}). {Tail(outcome.Stderr)}");

        var status = document!["status"]?.GetValue<string>();
        var version = document["engine"]?["version"]?.GetValue<string>();
        if (status == "unavailable")
        {
            return new EngineAvailability(component, false, null,
                $"{FirstError(document) ?? "nautilus_trader is not installed"}. Install it with: pip install nautilus_trader=={NautilusWorkerOptions.SupportedEngineVersion}");
        }

        if (status != "available" || version is null)
            return new EngineAvailability(component, false, version, $"Unexpected probe status '{status}'.");
        if (version != NautilusWorkerOptions.SupportedEngineVersion && !_options.AllowUntestedEngineVersion)
        {
            return new EngineAvailability(component, false, version,
                $"nautilus_trader {version} is installed; this adapter is validated against {NautilusWorkerOptions.SupportedEngineVersion}. Install that version, or allow untested versions explicitly.");
        }

        return new EngineAvailability(component, true, version,
            version == NautilusWorkerOptions.SupportedEngineVersion
                ? $"nautilus_trader {version} ready."
                : $"nautilus_trader {version} ready (untested version, allowed by configuration).");
    }

    /// <summary>Runs <paramref name="scenario"/> on NautilusTrader and normalizes the result.</summary>
    public async Task<EngineRunResult> RunAsync(EngineScenario scenario, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        var unsupported = UnsupportedFeatures(scenario);
        if (unsupported.Count > 0)
            return EngineRunResult.NotRun(Identity(null), EngineRunStatus.Rejected, unsupported: unsupported);

        var availability = await ProbeAsync(ct).ConfigureAwait(false);
        if (!availability.IsAvailable)
            return EngineRunResult.NotRun(Identity(availability.EngineVersion), EngineRunStatus.Unavailable, errors: [availability.Detail]);

        var python = ResolveExecutable(_options.PythonExecutable)!;
        var outcome = await _runner.RunAsync(python, ["-I", _options.WorkerScriptPath], BuildRequest(scenario),
            _options.Timeout, ct).ConfigureAwait(false);
        var result = Interpret(scenario, availability.EngineVersion!, outcome);
        if (result.Status == EngineRunStatus.Completed && availability.EngineVersion != NautilusWorkerOptions.SupportedEngineVersion)
        {
            result = result with
            {
                Warnings = [.. result.Warnings, $"nautilus_trader {availability.EngineVersion} is not the validated version {NautilusWorkerOptions.SupportedEngineVersion}."]
            };
        }

        return result;
    }

    internal static string BuildRequest(EngineScenario scenario)
    {
        var bars = new JsonArray();
        foreach (var bar in scenario.Bars)
        {
            bars.Add(new JsonObject
            {
                ["closeTimeUtc"] = bar.CloseTimeUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                ["open"] = CanonicalDecimal.Format(bar.Open),
                ["high"] = CanonicalDecimal.Format(bar.High),
                ["low"] = CanonicalDecimal.Format(bar.Low),
                ["close"] = CanonicalDecimal.Format(bar.Close),
                ["volume"] = bar.Volume.ToString(CultureInfo.InvariantCulture)
            });
        }

        var orders = new JsonArray();
        foreach (var order in scenario.Orders)
        {
            var node = new JsonObject
            {
                ["barIndex"] = order.BarIndex,
                ["side"] = order.Side == ScenarioOrderSide.Buy ? "buy" : "sell",
                ["quantity"] = CanonicalDecimal.Format(order.Quantity),
                ["type"] = order.Type switch
                {
                    ScenarioOrderType.Limit => "limit",
                    ScenarioOrderType.StopMarket => "stop_market",
                    ScenarioOrderType.StopLimit => "stop_limit",
                    _ => "market"
                }
            };
            if (order.LimitPrice is { } limitPrice)
                node["limitPrice"] = CanonicalDecimal.Format(limitPrice);
            if (order.StopPrice is { } stopPrice)
                node["stopPrice"] = CanonicalDecimal.Format(stopPrice);
            if (order.Type != ScenarioOrderType.Market)
            {
                node["timeInForce"] = order.TimeInForce switch
                {
                    ScenarioTimeInForce.Day => "day",
                    ScenarioTimeInForce.ImmediateOrCancel => "ioc",
                    _ => "gtc"
                };
            }

            orders.Add(node);
        }

        var request = new JsonObject
        {
            ["schema"] = RequestSchema,
            ["runId"] = scenario.ScenarioId + "@" + scenario.Version,
            ["instrument"] = new JsonObject
            {
                ["symbol"] = scenario.Instrument.Symbol,
                ["venue"] = "SIM",
                ["currency"] = scenario.Instrument.Currency.ToUpperInvariant(),
                ["pricePrecision"] = scenario.Instrument.PricePrecision,
                ["kind"] = "equity",
                ["multiplier"] = CanonicalDecimal.Format(scenario.Instrument.ContractMultiplier)
            },
            ["barSpec"] = InferBarSpec(scenario),
            ["startingCash"] = new JsonArray(new JsonObject
            {
                ["currency"] = scenario.Instrument.Currency.ToUpperInvariant(),
                ["amount"] = CanonicalDecimal.Format(scenario.StartingCash)
            }),
            ["bars"] = bars,
            ["orders"] = orders,
            ["fees"] = scenario.PerUnitCommission == 0
                ? new JsonObject { ["kind"] = "none" }
                : new JsonObject { ["kind"] = "per_unit", ["perUnit"] = CanonicalDecimal.Format(scenario.PerUnitCommission) },
            ["fill"] = new JsonObject { ["slippageProbability"] = "0", ["seed"] = 0 }
        };
        return request.ToJsonString();
    }

    private static string InferBarSpec(EngineScenario scenario)
        => scenario.Bars.Count > 1 && scenario.Bars[1].CloseTimeUtc - scenario.Bars[0].CloseTimeUtc < TimeSpan.FromHours(1)
            ? "1-MINUTE"
            : "1-DAY";

    internal EngineRunResult Interpret(EngineScenario scenario, string probedVersion, WorkerProcessOutcome outcome)
    {
        if (!outcome.Started)
            return EngineRunResult.NotRun(Identity(probedVersion), EngineRunStatus.Unavailable, errors: [$"Python could not start: {outcome.StartError}"]);
        if (outcome.TimedOut)
        {
            return EngineRunResult.NotRun(Identity(probedVersion), EngineRunStatus.TimedOut,
                errors: [$"The worker did not finish within {_options.Timeout.TotalSeconds:0} seconds and was stopped."]);
        }

        if (!TryParseDocument(outcome.Stdout, out var document, out var parseError))
        {
            return EngineRunResult.NotRun(Identity(probedVersion), EngineRunStatus.Failed,
                errors: [$"The worker exited with code {outcome.ExitCode} without a valid result document ({parseError}). {Tail(outcome.Stderr)}".TrimEnd()]);
        }

        var version = document!["engine"]?["version"]?.GetValue<string>() ?? probedVersion;
        var identity = Identity(version);
        var errors = Strings(document["errors"]);
        var unsupported = Strings(document["unsupported"]);
        var warnings = Strings(document["warnings"]);
        var status = document["status"]?.GetValue<string>();
        switch (status)
        {
            case "completed":
                break;
            case "rejected":
                return EngineRunResult.NotRun(identity, EngineRunStatus.Rejected, errors, unsupported);
            case "unavailable":
                return EngineRunResult.NotRun(identity, EngineRunStatus.Unavailable, errors);
            default:
                return EngineRunResult.NotRun(identity, EngineRunStatus.Failed,
                    errors.Count > 0 ? errors : [$"The worker reported status '{status}'."]);
        }

        if (version != probedVersion)
        {
            return EngineRunResult.NotRun(identity, EngineRunStatus.Failed,
                [$"The worker ran nautilus_trader {version}, but the probe found {probedVersion}; the environment changed during the run."]);
        }

        var problems = new List<string>();
        var fills = new List<NormalizedFill>();
        var seenFillIds = new HashSet<string>(StringComparer.Ordinal);
        var orderKeys = scenario.Orders.Select(o => (o.BarIndex, o.Side, o.Type, o.LimitPrice, o.StopPrice, o.TimeInForce)).ToHashSet();
        foreach (var node in document["fills"]?.AsArray() ?? [])
        {
            var fillId = node?["tradeId"]?.GetValue<string>();
            var barIndex = node?["barIndex"]?.GetValue<int?>();
            var side = node?["side"]?.GetValue<string>() switch
            {
                "buy" => ScenarioOrderSide.Buy,
                "sell" => ScenarioOrderSide.Sell,
                _ => (ScenarioOrderSide?)null
            };
            // Adapter 1.0 workers did not report the order type; they could only run market orders.
            var orderType = (node?["orderType"]?.GetValue<string>() ?? "market") switch
            {
                "market" => ScenarioOrderType.Market,
                "limit" => ScenarioOrderType.Limit,
                "stop_market" => ScenarioOrderType.StopMarket,
                _ => (ScenarioOrderType?)null
            };
            // Adapter 1.3 and earlier workers ran good-til-cancelled limit and stop orders only.
            var timeInForce = (node?["timeInForce"]?.GetValue<string>() ?? "gtc") switch
            {
                "gtc" => ScenarioTimeInForce.GoodTilCancelled,
                "day" => ScenarioTimeInForce.Day,
                "ioc" => ScenarioTimeInForce.ImmediateOrCancel,
                _ => (ScenarioTimeInForce?)null
            };
            decimal? limitPrice = null;
            if (node?["limitPrice"]?.GetValue<string>() is { } limitText)
            {
                if (!CanonicalDecimal.TryParse(limitText, out var parsedLimit))
                {
                    problems.Add($"A fill's limit price could not be read: {node.ToJsonString()}");
                    continue;
                }

                limitPrice = parsedLimit;
            }

            decimal? stopPrice = null;
            if (node?["stopPrice"]?.GetValue<string>() is { } stopText)
            {
                if (!CanonicalDecimal.TryParse(stopText, out var parsedStop))
                {
                    problems.Add($"A fill's stop price could not be read: {node.ToJsonString()}");
                    continue;
                }

                stopPrice = parsedStop;
            }

            if (fillId is null || barIndex is null || side is null || orderType is null || timeInForce is null
                || !CanonicalDecimal.TryParse(node!["quantity"]?.GetValue<string>(), out var quantity)
                || !CanonicalDecimal.TryParse(node["price"]?.GetValue<string>(), out var price)
                || !CanonicalDecimal.TryParse(node["fee"]?.GetValue<string>(), out var fee)
                || node["feeCurrency"]?.GetValue<string>() is not { } feeCurrency)
            {
                problems.Add($"A fill could not be read: {node?.ToJsonString()}");
                continue;
            }

            // A fill reported twice must count once; a repeated trade id is a protocol fault, not a second execution.
            if (!seenFillIds.Add(fillId))
            {
                problems.Add($"Fill {fillId} was reported more than once.");
                continue;
            }

            if (!orderKeys.Contains((barIndex.Value, side.Value, orderType.Value, limitPrice, stopPrice, timeInForce.Value)))
            {
                problems.Add($"Fill {fillId} does not match any scheduled order (bar {barIndex}, {side}, {orderType}"
                    + (stopPrice is { } st ? $" stop {CanonicalDecimal.Format(st)}" : string.Empty)
                    + (limitPrice is { } l ? $" @ {CanonicalDecimal.Format(l)}" : string.Empty) + ").");
                continue;
            }

            // A limit fill worse than its own limit is impossible on a real venue; refuse the run rather than report it.
            if (limitPrice is { } limit && !LimitFillConventions.IsMarketable(side.Value, limit, price))
            {
                problems.Add($"Fill {fillId} at {CanonicalDecimal.Format(price)} is worse than its order's limit price {CanonicalDecimal.Format(limit)}.");
                continue;
            }

            DateTimeOffset? eventTime = node["eventTimeUtcNanos"] is JsonValue timestamp
                && timestamp.TryGetValue<string>(out var rawTime) && long.TryParse(rawTime, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var nanos)
                ? DateTimeOffset.UnixEpoch.AddTicks(nanos / 100)
                : null;

            // Validation keeps stops outside the market at submission, so a stop can only trigger on a later bar.
            if (stopPrice is not null && barIndex.Value >= 0 && barIndex.Value < scenario.Bars.Count
                && eventTime is { } stamped && stamped <= scenario.Bars[barIndex.Value].CloseTimeUtc)
            {
                problems.Add($"Fill {fillId} for a stop order is stamped at or before its submission bar's close; a stop cannot fill before the next bar.");
                continue;
            }
            // A day order cannot fill after the session it expires in, nor an immediate order after its one evaluation.
            var order = scenario.Orders.First(o => (o.BarIndex, o.Side, o.Type, o.LimitPrice, o.StopPrice, o.TimeInForce)
                == (barIndex.Value, side.Value, orderType.Value, limitPrice, stopPrice, timeInForce.Value));
            if (timeInForce != ScenarioTimeInForce.GoodTilCancelled
                && (eventTime is null || eventTime.Value < scenario.Bars[order.BarIndex].CloseTimeUtc))
            {
                problems.Add($"Fill {fillId} for a {timeInForce} order needs a valid timestamp at or after submission.");
                continue;
            }

            var lastBar = timeInForce switch
            {
                ScenarioTimeInForce.Day => TimeInForceConventions.LastEligibleBarForDayOrder(
                    TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission, scenario, order.BarIndex),
                ScenarioTimeInForce.ImmediateOrCancel => order.BarIndex,
                _ => scenario.Bars.Count - 1
            };
            if (eventTime is { } at && lastBar >= 0 && lastBar < scenario.Bars.Count && at > scenario.Bars[lastBar].CloseTimeUtc)
            {
                problems.Add($"Fill {fillId} for a {timeInForce} order is stamped after bar {lastBar}'s close, when the order had already expired or been cancelled.");
                continue;
            }

            fills.Add(new NormalizedFill(barIndex.Value, side.Value, quantity, price, fee, feeCurrency.ToUpperInvariant(), eventTime, fillId,
                orderType.Value, limitPrice, stopPrice, timeInForce.Value));
        }

        foreach (var group in scenario.Orders.GroupBy(o => (o.BarIndex, o.Side, o.Type, o.LimitPrice, o.StopPrice, o.TimeInForce)))
        {
            var ordered = group.Sum(o => o.Quantity);
            var filled = fills.Where(f => (f.SubmittedBarIndex, f.Side, f.OrderType, f.LimitPrice, f.StopPrice, f.TimeInForce) == group.Key)
                .Sum(f => f.Quantity);
            if (filled > ordered)
                problems.Add($"Order at bar {group.Key.BarIndex} filled {CanonicalDecimal.Format(filled)}, more than the {CanonicalDecimal.Format(ordered)} ordered.");
        }

        if (problems.Count > 0)
            return EngineRunResult.NotRun(identity, EngineRunStatus.Failed, problems);

        var cash = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var (currency, amount) in document["endingCash"]?.AsObject() ?? [])
        {
            if (!CanonicalDecimal.TryParse(amount?.GetValue<string>(), out var value))
                return EngineRunResult.NotRun(identity, EngineRunStatus.Failed, [$"Ending cash for {currency} is not a decimal."]);
            cash[currency.ToUpperInvariant()] = value;
        }

        var positions = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var node in document["positions"]?.AsArray() ?? [])
        {
            if (node?["symbol"]?.GetValue<string>() is { } symbol
                && CanonicalDecimal.TryParse(node["quantity"]?.GetValue<string>(), out var quantity)
                && quantity != 0)
            {
                positions[symbol] = positions.GetValueOrDefault(symbol) + quantity;
            }
        }

        var engineAssumptions = document["effectiveAssumptions"]?.AsObject();
        var assumptions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [EngineAssumptionKeys.FillConvention] = engineAssumptions?["fillTiming"]?.GetValue<string>() == "submitted-on-bar-close-fills-at-close"
                ? BarFillConventions.SubmissionBarClose
                : "unknown",
            [EngineAssumptionKeys.FeePerUnit] = CanonicalDecimal.TryParse(engineAssumptions?["effectiveFeePerUnit"]?.GetValue<string>(), out var effectiveFee)
                ? CanonicalDecimal.Format(effectiveFee)
                : "unknown",
            [EngineAssumptionKeys.SlippageBps] = engineAssumptions?["slippageProbability"]?.GetValue<string>() == "0" ? "0" : "unknown",
            [EngineAssumptionKeys.AccountType] = engineAssumptions?["accountType"]?.GetValue<string>()?.ToLowerInvariant() ?? "unknown",
            [EngineAssumptionKeys.Currency] = scenario.Instrument.Currency.ToUpperInvariant(),
            ["nautilus.omsType"] = engineAssumptions?["omsType"]?.GetValue<string>() ?? "unknown",
            ["nautilus.barExecution"] = engineAssumptions?["barExecution"]?.ToJsonString() ?? "unknown",
            ["nautilus.randomSeed"] = engineAssumptions?["randomSeed"]?.ToJsonString() ?? "unknown"
        };
        if (scenario.HasLimitOrders)
        {
            // Map the engine's declared limit execution settings to a convention only when they are
            // exactly the ones the convention was observed under; anything else stays "unknown" and
            // can never look comparable.
            var limitModel = engineAssumptions?["limitFillModel"]?.GetValue<string>();
            var probFillOnLimit = engineAssumptions?["probFillOnLimit"]?.GetValue<string>();
            var liquidityConsumption = engineAssumptions?["liquidityConsumption"]?.ToJsonString();
            var adaptiveOrdering = engineAssumptions?["barAdaptiveHighLowOrdering"]?.ToJsonString();
            assumptions[EngineAssumptionKeys.LimitFillConvention] =
                limitModel == "l1-bar-marketable-at-submission-close-else-touch-at-limit"
                && CanonicalDecimal.TryParse(probFillOnLimit, out var probability) && probability == 1m
                && liquidityConsumption == "false" && adaptiveOrdering == "false"
                    ? LimitFillConventions.MarketableAtSubmissionElseTouchAtLimit
                    : "unknown";
            assumptions["nautilus.probFillOnLimit"] = probFillOnLimit ?? "unknown";
            assumptions["nautilus.liquidityConsumption"] = liquidityConsumption ?? "unknown";
            assumptions["nautilus.barAdaptiveHighLowOrdering"] = adaptiveOrdering ?? "unknown";
            assumptions["nautilus.limitTimeInForce"] = engineAssumptions?["limitTimeInForce"]?.GetValue<string>() ?? "unknown";
        }

        if (scenario.HasStopMarketOrders)
        {
            var stopModel = engineAssumptions?["stopMarketFillModel"]?.GetValue<string>();
            var triggerType = engineAssumptions?["stopTriggerType"]?.GetValue<string>();
            var adaptiveOrdering = engineAssumptions?["barAdaptiveHighLowOrdering"]?.ToJsonString();
            assumptions[EngineAssumptionKeys.StopMarketFillConvention] =
                stopModel == "l1-bar-touch-at-stop-gap-at-open" && triggerType == "LAST_PRICE" && adaptiveOrdering == "false"
                    ? StopFillConventions.TouchAtStopGapAtOpen
                    : "unknown";
            assumptions["nautilus.stopTriggerType"] = triggerType ?? "unknown";
            assumptions["nautilus.rejectStopOrders"] = engineAssumptions?["rejectStopOrders"]?.ToJsonString() ?? "unknown";
        }

        if (scenario.HasDayOrders)
        {
            // The venue never expires a DAY order (observed in 1.231.0), so the adapter cancels it itself
            // once the first session after submission has traded; only that exact mechanism maps.
            var dayModel = engineAssumptions?["dayExpiryModel"]?.GetValue<string>();
            assumptions[EngineAssumptionKeys.DayTimeInForceConvention] = dayModel == "adapter-cancels-after-first-session-bar-after-submission"
                ? TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission
                : "unknown";
            assumptions["nautilus.dayExpiryModel"] = dayModel ?? "unknown";
            assumptions["nautilus.venueDayExpiry"] = engineAssumptions?["venueDayExpiry"]?.GetValue<string>() ?? "unknown";
        }

        if (scenario.HasImmediateOrCancelOrders)
        {
            var iocModel = engineAssumptions?["iocModel"]?.GetValue<string>();
            assumptions[EngineAssumptionKeys.ImmediateOrCancelConvention] = iocModel == "venue-at-submission-against-last-close-then-cancel"
                ? TimeInForceConventions.IocAtSubmissionCloseThenCancel
                : "unknown";
            assumptions["nautilus.iocModel"] = iocModel ?? "unknown";
        }

        if (scenario.HasOrdersAboveQuarterBarVolume)
        {
            // Declared only when a bar's volume can change fills, so earlier evidence keeps its hashes.
            // The rule was characterised for exactly these settings; anything else stays "unknown".
            var liquidityModel = engineAssumptions?["barLiquidityModel"]?.GetValue<string>();
            var bookType = engineAssumptions?["bookType"]?.GetValue<string>();
            var liquidityConsumption = engineAssumptions?["liquidityConsumption"]?.ToJsonString();
            var adaptiveOrdering = engineAssumptions?["barAdaptiveHighLowOrdering"]?.ToJsonString();
            assumptions[EngineAssumptionKeys.BarLiquidityConvention] =
                liquidityModel == "l1-bar-last-print-size-then-one-tick-through" && bookType == "L1_MBP"
                && liquidityConsumption == "false" && adaptiveOrdering == "false"
                    ? BarLiquidityConventions.LastPrintSizeThenOneTickThrough
                    : "unknown";
            assumptions["nautilus.bookType"] = bookType ?? "unknown";
            assumptions["nautilus.liquidityConsumption"] = liquidityConsumption ?? "unknown";
            assumptions["nautilus.barAdaptiveHighLowOrdering"] = adaptiveOrdering ?? "unknown";
        }

        return new EngineRunResult(identity, EngineRunStatus.Completed, fills, cash, positions, assumptions, warnings, [], []);
    }

    private static bool TryParseDocument(string stdout, out JsonObject? document, out string? error)
    {
        document = null;
        error = null;
        // The protocol is one JSON line; anything a library printed before it is ignored.
        var line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        if (line is null)
        {
            error = "no output";
            return false;
        }

        try
        {
            document = JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }

        if (document?["schema"]?.GetValue<string>() != ResultSchema)
        {
            error = $"expected schema {ResultSchema}";
            document = null;
            return false;
        }

        return true;
    }

    private static List<string> Strings(JsonNode? node)
        => node is JsonArray array ? array.Select(item => item?.ToString() ?? string.Empty).ToList() : [];

    private static string? FirstError(JsonObject document) => Strings(document["errors"]).FirstOrDefault();

    private static string Tail(string stderr)
    {
        var trimmed = stderr.Trim();
        return trimmed.Length <= 600 ? trimmed : "…" + trimmed[^600..];
    }

    /// <summary>Resolves a bare executable name against PATH; returns absolute paths unchanged if they exist.</summary>
    internal static string? ResolveExecutable(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable))
            return null;
        if (Path.IsPathFullyQualified(executable))
            return File.Exists(executable) ? executable : null;

        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions.Prepend(string.Empty).Distinct())
            {
                var candidate = Path.Combine(directory, executable + extension);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
        }

        return null;
    }
}
