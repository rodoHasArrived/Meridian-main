using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Backtesting.Sdk.Strategies.Composed;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Wire format of the strategy builder API. The builder owns its serialization instead of
/// borrowing the host's options, so the contract (camelCase names, enums as strings, unknown
/// request properties rejected, omitted settings keeping their defaults) is the same on every
/// host and in every test.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    UseStringEnumConverter = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(StrategyDefinition))]
[JsonSerializable(typeof(StrategyBuilderCatalog))]
[JsonSerializable(typeof(StrategyBuilderValidation))]
[JsonSerializable(typeof(IReadOnlyList<StrategyBuilderExample>))]
[JsonSerializable(typeof(IReadOnlyList<StrategyBuilderDefinitionSummary>))]
[JsonSerializable(typeof(StrategyBuilderSavedDefinition))]
[JsonSerializable(typeof(StrategyBuilderSaveRequest))]
[JsonSerializable(typeof(StrategyBuilderSaveResponse))]
[JsonSerializable(typeof(StrategyBuilderBacktestRequest))]
[JsonSerializable(typeof(StrategyBuilderBacktestResponse))]
[JsonSerializable(typeof(StrategyBuilderError))]
[JsonSerializable(typeof(StrategyBuilderSweepRequest))]
[JsonSerializable(typeof(StrategyBuilderSweepResponse))]
[JsonSerializable(typeof(StrategyBuilderWalkForwardRequest))]
[JsonSerializable(typeof(StrategyBuilderWalkForwardResponse))]
[JsonSerializable(typeof(StrategyBuilderCostSensitivityRequest))]
[JsonSerializable(typeof(StrategyBuilderCostSensitivityResponse))]
[JsonSerializable(typeof(StrategyBuilderDividendHistory))]
[JsonSerializable(typeof(IReadOnlyList<StrategyBuilderDividendSummary>))]
[JsonSerializable(typeof(StrategyBuilderDividendImportRequest))]
[JsonSerializable(typeof(StrategyBuilderDividendImportResult))]
[JsonSerializable(typeof(StrategyBuilderThesis))]
[JsonSerializable(typeof(StrategyBuilderThesisRevision))]
[JsonSerializable(typeof(StrategyBuilderEvidenceRecord))]
[JsonSerializable(typeof(StrategyBuilderReproductionCheck))]
[JsonSerializable(typeof(StrategyBuilderRecordEvidenceRequest))]
[JsonSerializable(typeof(StrategyBuilderEvidenceResult))]
[JsonSerializable(typeof(StrategyBuilderResearchFile))]
public sealed partial class StrategyBuilderJsonContext : JsonSerializerContext;

/// <summary>Error body of a refused strategy builder request.</summary>
/// <param name="Error">What went wrong, for the operator.</param>
/// <param name="CurrentRevision">On a save conflict, the revision now stored.</param>
public sealed record StrategyBuilderError(string Error, string? CurrentRevision = null);
