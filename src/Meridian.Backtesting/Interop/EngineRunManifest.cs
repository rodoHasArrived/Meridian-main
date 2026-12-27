namespace Meridian.Backtesting.Interop;

/// <summary>
/// Evidence for one engine run: which engine and version ran which exact inputs under which
/// effective assumptions, and a hash of what it produced. Two manifests are only a reproduction of
/// each other when their <see cref="ReproducibilityKey"/> matches; a run on another engine
/// version, scenario or assumption set is a different experiment even if the numbers agree.
/// </summary>
public sealed record EngineRunManifest(
    string Schema,
    string RunId,
    string ScenarioId,
    string ScenarioVersion,
    string ScenarioContentHash,
    bool SyntheticData,
    string DataProvenance,
    string InstrumentSymbol,
    string? CanonicalSecurityId,
    string Currency,
    decimal StartingCash,
    DateOnly SimulationFrom,
    DateOnly SimulationTo,
    EngineIdentity Engine,
    ExternalComponentDescriptor Component,
    IReadOnlyDictionary<string, string> EffectiveAssumptions,
    string AssumptionsHash,
    EngineRunStatus Status,
    string ResultContentHash,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Unsupported,
    IReadOnlyList<string> Errors,
    string RuntimeEnvironment,
    DateTimeOffset RecordedAtUtc)
{
    public const string CurrentSchema = "meridian.engine-run-manifest/v1";

    /// <summary>Identity of the experiment: inputs, engine, engine version, adapter and assumptions.</summary>
    public string ReproducibilityKey
        => CanonicalDecimal.Sha256(string.Join('\n',
            ScenarioContentHash,
            Engine.ComponentId,
            Engine.EngineVersion ?? "-",
            Engine.AdapterVersion ?? "-",
            AssumptionsHash));

    /// <summary>True when <paramref name="other"/> ran the same experiment.</summary>
    public bool IsSameExperimentAs(EngineRunManifest other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return string.Equals(ReproducibilityKey, other.ReproducibilityKey, StringComparison.Ordinal);
    }

    /// <summary>True when <paramref name="other"/> ran the same experiment and got byte-identical financial results.</summary>
    public bool ReproducedBy(EngineRunManifest other)
        => IsSameExperimentAs(other)
           && Status == EngineRunStatus.Completed
           && other.Status == EngineRunStatus.Completed
           && string.Equals(ResultContentHash, other.ResultContentHash, StringComparison.Ordinal);

    public static EngineRunManifest Create(
        string runId,
        EngineScenario scenario,
        EngineRunResult result,
        ExternalComponentDescriptor component,
        string runtimeEnvironment,
        DateTimeOffset recordedAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(component);
        return new EngineRunManifest(
            CurrentSchema,
            runId,
            scenario.ScenarioId,
            scenario.Version,
            scenario.ContentHash(),
            scenario.IsSynthetic,
            scenario.DataProvenance,
            scenario.Instrument.Symbol,
            scenario.Instrument.CanonicalSecurityId,
            scenario.Instrument.Currency.ToUpperInvariant(),
            scenario.StartingCash,
            scenario.Bars.Count > 0 ? scenario.Bars[0].SessionDate : default,
            scenario.Bars.Count > 0 ? scenario.Bars[^1].SessionDate : default,
            result.Engine,
            component,
            result.EffectiveAssumptions,
            result.AssumptionsHash(),
            result.Status,
            result.ContentHash(),
            result.Warnings,
            result.Unsupported,
            result.Errors,
            runtimeEnvironment,
            recordedAtUtc);
    }
}
