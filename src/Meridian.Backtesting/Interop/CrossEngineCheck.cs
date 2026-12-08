using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.InteropServices;
using Meridian.Storage.Archival;

namespace Meridian.Backtesting.Interop;

/// <summary>Built-in synthetic scenarios for engine checks. Never observed market data.</summary>
public static class SyntheticEngineScenarios
{
    /// <summary>
    /// Four daily bars; buy 100 at bar 0's close and sell 100 at bar 2's close, $0.005 per share.
    /// Hand-checkable: submission-close fills are 100.50 and 102.40; next-bar midpoint fills are
    /// 101.175 and 101.70.
    /// </summary>
    public static EngineScenario RoundTrip(decimal perUnitCommission = 0.005m)
    {
        static ScenarioBar Bar(int day, decimal open, decimal high, decimal low, decimal close)
        {
            var session = new DateOnly(2026, 1, 5).AddDays(day);
            return new ScenarioBar(session, new DateTimeOffset(session.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero),
                open, high, low, close, 100_000);
        }

        return new EngineScenario(
            "synthetic.round-trip",
            "1",
            new ScenarioInstrument("SYNTH", null, "USD"),
            [
                Bar(0, 100.00m, 101.00m, 99.00m, 100.50m),
                Bar(1, 100.60m, 102.00m, 100.10m, 101.75m),
                Bar(2, 101.80m, 103.00m, 101.20m, 102.40m),
                Bar(3, 102.30m, 102.90m, 100.80m, 101.10m)
            ],
            [new ScheduledOrder(0, ScenarioOrderSide.Buy, 100m), new ScheduledOrder(2, ScenarioOrderSide.Sell, 100m)],
            StartingCash: 100_000m,
            PerUnitCommission: perUnitCommission,
            IsSynthetic: true,
            DataProvenance: "meridian:SyntheticEngineScenarios.RoundTrip");
    }
}

/// <summary>One engine's run and how it compares with the independent expectation for its convention.</summary>
public sealed record CrossEngineCheckEntry(
    EngineRunResult Result,
    EngineRunManifest Manifest,
    CrossEngineReconciliation? AgainstReference);

/// <summary>Results of running one scenario on every available engine.</summary>
public sealed record CrossEngineCheckReport(
    EngineScenario Scenario,
    IReadOnlyList<CrossEngineCheckEntry> Entries,
    CrossEngineReconciliation? NativeVersusNautilus);

/// <summary>
/// Runs a scenario on Meridian's native engine and, when available, NautilusTrader; checks each
/// against the independent reference for its own declared fill convention; then reconciles the two
/// engines and attributes their differences. Optional external engines that are missing degrade to
/// an explicit unavailable entry; the native run and its check always proceed.
/// </summary>
public static class CrossEngineCheck
{
    public static async Task<CrossEngineCheckReport> RunAsync(
        EngineScenario scenario,
        NautilusWorkerClient? nautilus,
        TimeProvider clock,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(clock);
        var runtime = $"{RuntimeInformation.FrameworkDescription}; {RuntimeInformation.OSDescription}";
        var entries = new List<CrossEngineCheckEntry>();

        var native = await NativeScenarioRunner.RunAsync(scenario, ct).ConfigureAwait(false);
        entries.Add(Entry(scenario, native, ExternalComponentCatalog.MeridianNative, runtime, clock));

        EngineRunResult? external = null;
        if (nautilus is not null)
        {
            external = await nautilus.RunAsync(scenario, ct).ConfigureAwait(false);
            entries.Add(Entry(scenario, external, ExternalComponentCatalog.NautilusTrader, runtime, clock));
        }

        var pair = external is { Status: EngineRunStatus.Completed } && native.Status == EngineRunStatus.Completed
            ? CrossEngineReconciler.Reconcile(native, external)
            : null;
        return new CrossEngineCheckReport(scenario, entries, pair);
    }

    private static CrossEngineCheckEntry Entry(EngineScenario scenario, EngineRunResult result,
        ExternalComponentDescriptor component, string runtime, TimeProvider clock)
    {
        CrossEngineReconciliation? check = null;
        if (result.Status == EngineRunStatus.Completed
            && result.EffectiveAssumptions.TryGetValue(EngineAssumptionKeys.FillConvention, out var convention))
        {
            var reference = ReferenceScenarioCalculator.Calculate(scenario, convention);
            if (reference.Status == EngineRunStatus.Completed)
                check = CrossEngineReconciler.Reconcile(reference, result);
        }

        var runId = $"{scenario.ScenarioId}.{component.Id}.{clock.GetUtcNow():yyyyMMddTHHmmssfffZ}";
        return new CrossEngineCheckEntry(result,
            EngineRunManifest.Create(runId, scenario, result, component, runtime, clock.GetUtcNow()), check);
    }

    /// <summary>Writes each manifest and the comparison as JSON files with atomic replacement.</summary>
    public static async Task<IReadOnlyList<string>> WriteEvidenceAsync(CrossEngineCheckReport report, string directory, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        Directory.CreateDirectory(directory);
        var written = new List<string>();
        foreach (var entry in report.Entries)
        {
            var path = Path.Combine(directory, $"manifest.{entry.Manifest.Engine.ComponentId}.json");
            await AtomicFileWriter.WriteAsync(path, ToJson(entry).ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct)
                .ConfigureAwait(false);
            written.Add(path);
        }

        if (report.NativeVersusNautilus is { } pair)
        {
            var path = Path.Combine(directory, "reconciliation.native-vs-nautilus.json");
            await AtomicFileWriter.WriteAsync(path, ToJson(pair).ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct)
                .ConfigureAwait(false);
            written.Add(path);
        }

        return written;
    }

    private static JsonObject ToJson(CrossEngineCheckEntry entry)
    {
        var m = entry.Manifest;
        var fills = new JsonArray();
        foreach (var fill in entry.Result.Fills)
        {
            fills.Add(new JsonObject
            {
                ["submittedBarIndex"] = fill.SubmittedBarIndex,
                ["side"] = fill.Side.ToString().ToLowerInvariant(),
                ["quantity"] = CanonicalDecimal.Format(fill.Quantity),
                ["price"] = CanonicalDecimal.Format(fill.Price),
                ["fee"] = CanonicalDecimal.Format(fill.Fee),
                ["feeCurrency"] = fill.FeeCurrency,
                ["eventTimeUtc"] = fill.EventTimeUtc?.ToString("O")
            });
        }

        return new JsonObject
        {
            ["schema"] = m.Schema,
            ["provenance"] = EngineRunResult.Provenance,
            ["runId"] = m.RunId,
            ["scenario"] = new JsonObject
            {
                ["id"] = m.ScenarioId,
                ["version"] = m.ScenarioVersion,
                ["contentHash"] = m.ScenarioContentHash,
                ["synthetic"] = m.SyntheticData,
                ["dataProvenance"] = m.DataProvenance,
                ["instrument"] = m.InstrumentSymbol,
                ["canonicalSecurityId"] = m.CanonicalSecurityId,
                ["currency"] = m.Currency,
                ["startingCash"] = CanonicalDecimal.Format(m.StartingCash),
                ["from"] = m.SimulationFrom.ToString("yyyy-MM-dd"),
                ["to"] = m.SimulationTo.ToString("yyyy-MM-dd")
            },
            ["engine"] = new JsonObject
            {
                ["componentId"] = m.Engine.ComponentId,
                ["version"] = m.Engine.EngineVersion,
                ["adapterVersion"] = m.Engine.AdapterVersion,
                ["license"] = m.Component.License,
                ["mechanism"] = m.Component.Mechanism.ToString(),
                ["upstream"] = m.Component.UpstreamRepository
            },
            ["effectiveAssumptions"] = new JsonObject(m.EffectiveAssumptions.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(p.Value)))),
            ["assumptionsHash"] = m.AssumptionsHash,
            ["reproducibilityKey"] = m.ReproducibilityKey,
            ["status"] = m.Status.ToString(),
            ["resultContentHash"] = m.ResultContentHash,
            ["fills"] = fills,
            ["endingCash"] = new JsonObject(entry.Result.EndingCash.Select(p =>
                KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(CanonicalDecimal.Format(p.Value))))),
            ["warnings"] = new JsonArray(m.Warnings.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()),
            ["unsupported"] = new JsonArray(m.Unsupported.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()),
            ["errors"] = new JsonArray(m.Errors.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()),
            ["againstReference"] = entry.AgainstReference is { } check ? ToJson(check) : null,
            ["runtime"] = m.RuntimeEnvironment,
            ["recordedAtUtc"] = m.RecordedAtUtc.ToString("O")
        };
    }

    private static JsonObject ToJson(CrossEngineReconciliation reconciliation)
    {
        var discrepancies = new JsonArray();
        foreach (var d in reconciliation.Discrepancies)
        {
            discrepancies.Add(new JsonObject
            {
                ["category"] = d.Category.ToString(),
                ["subject"] = d.Subject,
                ["left"] = d.Left,
                ["right"] = d.Right,
                ["difference"] = d.Difference is { } diff ? CanonicalDecimal.Format(diff) : null,
                ["attributedTo"] = d.AttributedTo
            });
        }

        return new JsonObject
        {
            ["left"] = reconciliation.Left.ToString(),
            ["right"] = reconciliation.Right.ToString(),
            ["bothCompleted"] = reconciliation.BothCompleted,
            ["assumptionsComparable"] = reconciliation.AssumptionsComparable,
            ["agrees"] = reconciliation.Agrees,
            ["unexplainedCount"] = reconciliation.Unexplained.Count,
            ["discrepancies"] = discrepancies
        };
    }
}
