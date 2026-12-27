using System.Globalization;
using System.Text.RegularExpressions;
using Meridian.Application.Commands;
using Meridian.Backtesting.Interop;
using Meridian.Backtesting.Portfolio.BrokerFees;
using Meridian.Backtesting.Sdk;

namespace Meridian;

/// <summary>
/// Host-level commands for external financial-engine interoperability. They never touch the data
/// root, ledger, Security Master or any brokerage: every run uses synthetic scenarios and writes
/// evidence only where <c>--output</c> points.
/// <list type="bullet">
///   <item><c>--external-engines</c>: component provenance, NautilusTrader readiness, broker fee schedules.</item>
///   <item><c>--fee-quote --schedule &lt;id&gt; --instrument &lt;class&gt; --quantity &lt;n&gt; --price &lt;p&gt;</c>: price one order with a ported schedule.</item>
///   <item><c>--cross-engine-check [--scenario round-trip|limit-ladder|stop-market-ladder|stop-limit-ladder|thin-liquidity|time-in-force-ladder] [--native-fill-conservatism conservative|optimistic] [--native-max-participation &lt;0..1&gt;] [--output &lt;dir&gt;]</c>:
///   run a synthetic scenario on the native engine and NautilusTrader, check each against the independent expectation for its
///   declared conventions, and reconcile. A scenario with limit orders also reports the expectation under every limit convention;
///   one whose orders exceed a quarter of a bar's volume (or a capped native run) reports it under every liquidity convention.</item>
///   <item><c>--calendar-check</c>: compare the US equity calendar with LEAN's exchange hours; see <see cref="ExchangeCalendarCli"/>.</item>
/// </list>
/// NautilusTrader is located through <c>--nautilus-python</c> or <c>MERIDIAN_NAUTILUS_PYTHON</c>.
/// </summary>
internal static class ExternalEngineCli
{
    private static readonly string[] Verbs = ["--external-engines", "--fee-quote", "--cross-engine-check", "--calendar-check"];

    public static bool Handles(string[] args) => Verbs.Any(verb => CliArguments.HasFlag(args, verb));

    public static async Task<int> RunAsync(string[] args, CancellationToken ct = default)
    {
        try
        {
            if (CliArguments.HasFlag(args, "--fee-quote"))
                return FeeQuote(args);
            if (CliArguments.HasFlag(args, "--cross-engine-check"))
                return await CrossEngineCheckAsync(args, ct).ConfigureAwait(false);
            if (CliArguments.HasFlag(args, "--calendar-check"))
                return await ExchangeCalendarCli.RunAsync(args, ct).ConfigureAwait(false);
            return await ListAsync(args, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled.");
            return 1;
        }
    }

    private static NautilusWorkerClient NautilusClient(string[] args)
        => new(new NautilusWorkerOptions
        {
            PythonExecutable = CliArguments.GetValue(args, "--nautilus-python")
                ?? Environment.GetEnvironmentVariable(NautilusWorkerOptions.PythonEnvironmentVariable)
                ?? "python3",
            WorkerScriptPath = CliArguments.GetValue(args, "--nautilus-worker") ?? LocateWorkerScript(),
            AllowUntestedEngineVersion = CliArguments.HasFlag(args, "--allow-untested-engine-version")
        });

    private static string LocateWorkerScript()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, "tools", "interop", "nautilus_worker.py");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return Path.Combine(AppContext.BaseDirectory, "tools", "interop", "nautilus_worker.py");
    }

    private static async Task<int> ListAsync(string[] args, CancellationToken ct)
    {
        Console.WriteLine("External financial components");
        foreach (var component in ExternalComponentCatalog.All)
        {
            Console.WriteLine($"  {component.Id}  [{component.License}, {component.Mechanism}{(component.ModifiedByMeridian ? ", modified" : string.Empty)}]");
            Console.WriteLine($"    {component.UpstreamRepository}{(component.UpstreamPath is null ? string.Empty : "/" + component.UpstreamPath)}"
                + (component.UpstreamCommit is null ? string.Empty : $" @ {component.UpstreamCommit[..12]}")
                + (component.PinnedVersion is null ? string.Empty : $" (pinned {component.PinnedVersion})"));
        }

        var availability = await NautilusClient(args).ProbeAsync(ct).ConfigureAwait(false);
        Console.WriteLine();
        Console.WriteLine($"NautilusTrader: {(availability.IsAvailable ? "available" : "not available")} — {availability.Detail}");
        Console.WriteLine();
        Console.WriteLine("Broker fee schedules (use with --fee-quote --schedule <id>; a BrokerSchedule preset pins id and version)");
        foreach (var schedule in BrokerFeeScheduleCatalog.All)
        {
            var refusal = BrokerFeeScheduleSelection.EquityRefusal(schedule);
            Console.WriteLine($"  {schedule.Id,-36} {schedule.DisplayName} [{schedule.Version}] "
                + (refusal is null ? "native backtest: US equities" : "quotes only"));
        }
        return 0;
    }

    private static int FeeQuote(string[] args)
    {
        var scheduleId = CliArguments.GetValue(args, "--schedule");
        var schedule = scheduleId is null ? null : BrokerFeeScheduleCatalog.Find(scheduleId);
        if (schedule is null)
        {
            Console.Error.WriteLine($"Unknown or missing --schedule. Known: {string.Join(", ", BrokerFeeScheduleCatalog.All.Select(s => s.Id))}");
            return 2;
        }

        var currency = CliArguments.GetValue(args, "--currency");
        if (CliArguments.HasFlag(args, "--currency") && (string.IsNullOrWhiteSpace(currency) || currency.StartsWith("--", StringComparison.Ordinal)))
        {
            Console.Error.WriteLine("--currency requires a currency code.");
            return 2;
        }

        if (!Enum.TryParse<FeeInstrumentClass>(CliArguments.GetValue(args, "--instrument") ?? "Equity", ignoreCase: true, out var instrument)
            || !TryParseFeeNumber(CliArguments.GetValue(args, "--quantity"), out var quantity)
            || !TryParseFeeNumber(CliArguments.GetValue(args, "--price"), out var price))
        {
            Console.Error.WriteLine($"Usage: --fee-quote --schedule <id> --instrument <{string.Join('|', Enum.GetNames<FeeInstrumentClass>())}> --quantity <n> --price <p> [--market usa] [--currency USD] [--side buy|sell] [--multiplier 1] [--maker] [--opening true|false] [--underlying SPX] [--base-currency BTC]");
            return 2;
        }

        var sideText = CliArguments.GetValue(args, "--side");
        var side = string.Equals(sideText, "sell", StringComparison.OrdinalIgnoreCase) ? FeeOrderSide.Sell : FeeOrderSide.Buy;
        if (CliArguments.HasFlag(args, "--side") && side == FeeOrderSide.Buy && !string.Equals(sideText, "buy", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("--side requires buy or sell.");
            return 2;
        }

        bool? opening = CliArguments.GetValue(args, "--opening") is { } openingText && bool.TryParse(openingText, out var parsed) ? parsed : null;
        var multiplier = 1m;
        if (CliArguments.HasFlag(args, "--multiplier") &&
            !TryParseFeeNumber(CliArguments.GetValue(args, "--multiplier"), out multiplier))
        {
            Console.Error.WriteLine("--multiplier requires a decimal number.");
            return 2;
        }

        var request = new BrokerFeeRequest(
            instrument,
            CliArguments.GetValue(args, "--market") ?? "usa",
            side,
            quantity,
            price,
            (currency ?? "USD").ToUpperInvariant(),
            multiplier,
            CliArguments.HasFlag(args, "--maker"),
            opening,
            CliArguments.GetValue(args, "--underlying"),
            BaseCurrency: CliArguments.GetValue(args, "--base-currency"));

        var outcome = schedule.Quote(request);
        if (!outcome.IsSupported)
        {
            Console.WriteLine($"{schedule.Id}: not priced — {outcome.UnsupportedReason}");
            return 2;
        }

        Console.WriteLine($"{schedule.Id} [{outcome.ScheduleVersion}]: {CanonicalDecimal.Format(outcome.Amount!.Value)} {outcome.Currency}");
        Console.WriteLine($"  Source: {schedule.Provenance.UpstreamRepository}/{schedule.Provenance.UpstreamPath} ({schedule.Provenance.License}, modified by Meridian)");
        return 0;
    }

    private static bool TryParseFeeNumber(string? text, out decimal value)
    {
        // NumberStyles.Number alone also accepts malformed grouping, including "1,25" as 125.
        if (text?.Contains(',') == true && !Regex.IsMatch(text.Trim(), @"^[+-]?[0-9]{1,3}(,[0-9]{3})+(\.[0-9]*)?[+-]?$",
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
        {
            value = default;
            return false;
        }
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out value);
    }

    private static async Task<int> CrossEngineCheckAsync(string[] args, CancellationToken ct)
    {
        var scenarioName = CliArguments.GetValue(args, "--scenario") ?? "round-trip";
        if (!SyntheticEngineScenarios.ByName.TryGetValue(scenarioName, out var create))
        {
            Console.Error.WriteLine($"Unknown --scenario '{scenarioName}'. Known: {string.Join(", ", SyntheticEngineScenarios.ByName.Keys)}");
            return 2;
        }

        if (!Enum.TryParse<FillConservatism>(CliArguments.GetValue(args, "--native-fill-conservatism") ?? nameof(FillConservatism.Conservative),
                ignoreCase: true, out var conservatism) || !Enum.IsDefined(conservatism))
        {
            Console.Error.WriteLine("--native-fill-conservatism must be conservative or optimistic.");
            return 2;
        }

        var participation = 0m;
        var participationText = CliArguments.GetValue(args, "--native-max-participation");
        if (CliArguments.HasFlag(args, "--native-max-participation")
            && (!decimal.TryParse(participationText, NumberStyles.Number, CultureInfo.InvariantCulture, out participation)
                || participation is < 0m or > 1m))
        {
            Console.Error.WriteLine("--native-max-participation must be a fraction of bar volume between 0 and 1, for example 0.10.");
            return 2;
        }

        var scenario = create();
        if (decimal.TryParse(CliArguments.GetValue(args, "--fee-per-share"), NumberStyles.Number, CultureInfo.InvariantCulture, out var fee))
            scenario = scenario with { PerUnitCommission = fee, Version = scenario.Version + "+fee" + CanonicalDecimal.Format(fee) };
        Console.WriteLine($"Scenario {scenario.ScenarioId} v{scenario.Version} (synthetic, hash {scenario.ContentHash()[..16]})");

        var report = await CrossEngineCheck.RunAsync(scenario, NautilusClient(args), TimeProvider.System, conservatism, participation, ct).ConfigureAwait(false);
        foreach (var entry in report.Entries)
        {
            var result = entry.Result;
            Console.WriteLine();
            Console.WriteLine($"{result.Engine}: {result.Status}");
            foreach (var message in result.Errors.Concat(result.Unsupported))
                Console.WriteLine($"  ! {message}");
            foreach (var warning in result.Warnings)
                Console.WriteLine($"  warning: {warning}");
            if (result.Status != EngineRunStatus.Completed)
                continue;
            Console.WriteLine($"  fill convention {result.EffectiveAssumptions[EngineAssumptionKeys.FillConvention]}, fee/share {result.EffectiveAssumptions[EngineAssumptionKeys.FeePerUnit]}"
                + (result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.LimitFillConvention, out var limitConvention) ? $", limit convention {limitConvention}" : string.Empty)
                + (result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.StopMarketFillConvention, out var stopMarketConvention) ? $", stop-market convention {stopMarketConvention}" : string.Empty)
                + (result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.StopLimitFillConvention, out var stopLimitConvention) ? $", stop-limit convention {stopLimitConvention}" : string.Empty)
                + (result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.BarLiquidityConvention, out var liquidityConvention) ? $", liquidity {liquidityConvention}" : string.Empty)
                + (result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.ParticipationRate, out var participationRate) ? $" at {participationRate} of bar volume" : string.Empty)
                + (result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.DayTimeInForceConvention, out var dayConvention) ? $", day orders {dayConvention}" : string.Empty)
                + (result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.ImmediateOrCancelConvention, out var iocConvention) ? $", IOC orders {iocConvention}" : string.Empty));
            foreach (var fill in result.Fills)
                Console.WriteLine($"  bar {fill.SubmittedBarIndex} {TifLabel(fill.TimeInForce)}{fill.OrderType.ToString().ToLowerInvariant(),-10} {fill.Side,-4} {CanonicalDecimal.Format(fill.Quantity)} @ {CanonicalDecimal.Format(fill.Price)}  fee {CanonicalDecimal.Format(fill.Fee)} {fill.FeeCurrency}  ({fill.EventTimeUtc:yyyy-MM-dd})");
            Console.WriteLine($"  ending cash {string.Join(", ", result.EndingCash.Select(p => $"{CanonicalDecimal.Format(p.Value)} {p.Key}"))}");
            if (entry.AgainstReference is { } check)
            {
                Console.WriteLine(check.Discrepancies.Count == 0
                    ? "  matches the independent expectation for its declared convention"
                    : $"  differs from the independent expectation: {string.Join("; ", check.Discrepancies.Select(Describe))}");
            }
        }

        if (report.NativeVersusNautilus is { } pair)
        {
            Console.WriteLine();
            Console.WriteLine($"Native vs NautilusTrader: {(pair.Agrees ? "agree" : pair.AssumptionsComparable ? "DISAGREE under identical assumptions" : "differ; assumptions are not identical")}");
            foreach (var discrepancy in pair.Discrepancies)
                Console.WriteLine($"  {Describe(discrepancy)}");
            if (pair.Unexplained.Count > 0)
                Console.WriteLine($"  {pair.Unexplained.Count} difference(s) are not explained by any declared assumption.");
        }

        if (report.LimitConventionSensitivity.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Independent expectation under each limit convention (market orders: next-bar midpoint)");
            foreach (var outcome in report.LimitConventionSensitivity)
            {
                if (outcome.Reference.Status != EngineRunStatus.Completed)
                {
                    Console.WriteLine($"  {outcome.LimitFillConvention,-52} {outcome.Reference.Status} — {string.Join("; ", outcome.Reference.Unsupported)}");
                    continue;
                }

                var cash = string.Join(", ", outcome.Reference.EndingCash.Select(p => $"{CanonicalDecimal.Format(p.Value)} {p.Key}"));
                var limitFills = outcome.Reference.Fills.Where(f => f.OrderType == ScenarioOrderType.Limit)
                    .Select(f => $"{CanonicalDecimal.Format(f.Price)}@{f.EventTimeUtc:MM-dd}");
                Console.WriteLine($"  {outcome.LimitFillConvention,-52} cash {cash}  limit fills {string.Join(" ", limitFills)}");
            }
        }

        if (report.StopConventionSensitivity.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Independent expectation under each engine family's stop conventions (market orders: next-bar midpoint)");
            foreach (var outcome in report.StopConventionSensitivity)
            {
                var cash = string.Join(", ", outcome.Reference.EndingCash.Select(p => $"{CanonicalDecimal.Format(p.Value)} {p.Key}"));
                var stopFills = outcome.Reference.Fills.Where(f => f.OrderType is ScenarioOrderType.StopMarket or ScenarioOrderType.StopLimit)
                    .Select(f => $"{CanonicalDecimal.Format(f.Price)}@{f.EventTimeUtc:MM-dd}");
                Console.WriteLine($"  {outcome.Family.Name,-26} cash {cash}  stop fills {string.Join(" ", stopFills)}");
            }
        }

        if (report.TimeInForceConventionSensitivity.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Independent expectation under each engine family's day and immediate-or-cancel rules (market orders: next-bar midpoint)");
            foreach (var outcome in report.TimeInForceConventionSensitivity)
            {
                if (outcome.Reference.Status != EngineRunStatus.Completed)
                {
                    Console.WriteLine($"  {outcome.Family.Name,-36} {outcome.Reference.Status} — {string.Join("; ", outcome.Reference.Unsupported)}");
                    continue;
                }

                var cash = string.Join(", ", outcome.Reference.EndingCash.Select(p => $"{CanonicalDecimal.Format(p.Value)} {p.Key}"));
                var fills = outcome.Reference.Fills.Where(f => f.TimeInForce != ScenarioTimeInForce.GoodTilCancelled)
                    .Select(f => $"{(f.TimeInForce == ScenarioTimeInForce.Day ? "day" : "ioc")} {f.Side.ToString().ToLowerInvariant()} "
                        + $"{CanonicalDecimal.Format(f.Price)}@{f.EventTimeUtc:MM-dd}");
                Console.WriteLine($"  {outcome.Family.Name,-36} cash {cash}  fills {string.Join(", ", fills)}");
            }
        }

        if (report.LiquidityConventionSensitivity.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Independent expectation under each market-fill and liquidity convention");
            foreach (var outcome in report.LiquidityConventionSensitivity)
            {
                var label = $"{outcome.FillConvention}, {outcome.BarLiquidityConvention}"
                    + (outcome.ParticipationRate is { } rate ? $" {CanonicalDecimal.Format(rate)}" : string.Empty);
                if (outcome.Reference.Status != EngineRunStatus.Completed)
                {
                    Console.WriteLine($"  {label}: {outcome.Reference.Status} — {string.Join("; ", outcome.Reference.Unsupported)}");
                    continue;
                }

                var cash = string.Join(", ", outcome.Reference.EndingCash.Select(p => $"{CanonicalDecimal.Format(p.Value)} {p.Key}"));
                var marketFills = outcome.Reference.Fills.Where(f => f.OrderType == ScenarioOrderType.Market)
                    .Select(f => $"{CanonicalDecimal.Format(f.Quantity)}@{CanonicalDecimal.Format(f.Price)}");
                Console.WriteLine($"  {label}");
                Console.WriteLine($"    cash {cash}  market fills {string.Join(" ", marketFills)}");
            }
        }

        if (CliArguments.GetValue(args, "--output") is { } output)
        {
            foreach (var path in await CrossEngineCheck.WriteEvidenceAsync(report, output, ct).ConfigureAwait(false))
                Console.WriteLine($"Wrote {path}");
        }

        Console.WriteLine();
        Console.WriteLine("Results are simulation observations; nothing was posted to the ledger or any account.");
        return report.Entries.Any(e => e.AgainstReference is { Unexplained.Count: > 0 }) || report.NativeVersusNautilus is { Unexplained.Count: > 0 }
            ? 6
            : 0;
    }

    private static string TifLabel(ScenarioTimeInForce timeInForce) => timeInForce switch
    {
        ScenarioTimeInForce.Day => "day ",
        ScenarioTimeInForce.ImmediateOrCancel => "ioc ",
        _ => string.Empty
    };

    private static string Describe(EngineDiscrepancy d)
        => $"{d.Category} {d.Subject}: {d.Left ?? "-"} vs {d.Right ?? "-"}"
           + (d.Difference is { } diff ? $" (Δ {CanonicalDecimal.Format(diff)})" : string.Empty)
           + (d.AttributedTo is null ? " [unexplained]" : $" [explained by {d.AttributedTo}]");
}
