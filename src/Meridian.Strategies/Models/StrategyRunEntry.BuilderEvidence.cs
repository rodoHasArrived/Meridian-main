using System.Text.Json.Serialization;
using Meridian.Strategies.Artifacts;

namespace Meridian.Strategies.Models;

/// <summary>
/// Parameter names a run copied from recorded Strategy Builder evidence carries, so the run names the
/// definition, revision and evidence record it came from. All are part of the run's input hash.
/// </summary>
public static class StrategyBuilderRunParameters
{
    public const string DefinitionId = "strategyBuilder.definitionId";
    public const string DefinitionRevision = "strategyBuilder.definitionRevision";
    public const string EconomicFingerprint = "strategyBuilder.economicFingerprint";
    public const string EvidenceId = "strategyBuilder.evidenceId";
    public const string OutcomeFingerprint = "strategyBuilder.outcomeFingerprint";
    public const string AssumptionsSha256 = "strategyBuilder.assumptionsSha256";
}

public sealed partial record StrategyRunEntry
{
    /// <summary>Why a run that came from Strategy Builder research can never be promoted.</summary>
    public const string ResearchOnlyReason =
        "Strategy Builder research is kept for history and comparison only. It cannot be promoted to paper or live, because Meridian has no approved way to trade a Strategy Builder definition.";

    /// <summary>True for a run of a Strategy Builder definition, which nothing can execute.</summary>
    [JsonIgnore]
    public bool IsResearchOnly => StrategyId.StartsWith(StrategyArtifact.ComposedResearchPrefix, StringComparison.Ordinal);

    /// <summary>
    /// True when the run is a copy of one recorded Strategy Builder backtest. Its result holds the
    /// headline figures the record kept; it has no fills, equity curve, positions or ledger.
    /// </summary>
    [JsonIgnore]
    public bool IsStrategyBuilderEvidence =>
        IsResearchOnly && !string.IsNullOrWhiteSpace(ParameterSet?.GetValueOrDefault(StrategyBuilderRunParameters.EvidenceId));
}
