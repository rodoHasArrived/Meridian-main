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
[JsonSerializable(typeof(StrategyBuilderSaveScanRequest))]
[JsonSerializable(typeof(StrategyBuilderSavedScan))]
[JsonSerializable(typeof(IReadOnlyList<StrategyBuilderSavedScan>))]
[JsonSerializable(typeof(StrategyBuilderSavedScanRun))]
[JsonSerializable(typeof(StrategyBuilderUniverseScanRequest))]
[JsonSerializable(typeof(StrategyBuilderUniverseScanResponse))]
[JsonSerializable(typeof(StrategyBuilderSignalScanRequest))]
[JsonSerializable(typeof(StrategyBuilderSignalScanResponse))]
[JsonSerializable(typeof(StrategyBuilderPairStatisticsRequest))]
[JsonSerializable(typeof(StrategyBuilderPairStatisticsResponse))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(StrategyBuilderSweepRequest))]
[JsonSerializable(typeof(StrategyBuilderSweepResponse))]
[JsonSerializable(typeof(StrategyBuilderWalkForwardRequest))]
[JsonSerializable(typeof(StrategyBuilderWalkForwardResponse))]
[JsonSerializable(typeof(StrategyBuilderStudyRunStart))]
[JsonSerializable(typeof(StrategyBuilderStudyRunRecord))]
[JsonSerializable(typeof(StrategyBuilderStudyRunSummary))]
[JsonSerializable(typeof(StrategyBuilderStudyRunDetail))]
[JsonSerializable(typeof(StrategyBuilderStudyRunList))]
[JsonSerializable(typeof(ResearchProjectInput))]
[JsonSerializable(typeof(ResearchProjectUpdate))]
[JsonSerializable(typeof(ResearchProjectArchive))]
[JsonSerializable(typeof(ResearchProject))]
[JsonSerializable(typeof(ResearchPage<ResearchProject>), TypeInfoPropertyName = "ResearchProjectPage")]
[JsonSerializable(typeof(ResearchExperimentCreate))]
[JsonSerializable(typeof(ResearchExperiment))]
[JsonSerializable(typeof(ResearchPage<ResearchExperiment>), TypeInfoPropertyName = "ResearchExperimentPage")]
[JsonSerializable(typeof(ResearchSubmission))]
[JsonSerializable(typeof(ResearchAttempt))]
[JsonSerializable(typeof(ResearchPage<ResearchAttempt>), TypeInfoPropertyName = "ResearchAttemptPage")]
[JsonSerializable(typeof(ResearchHistoricalResult))]
[JsonSerializable(typeof(ResearchLineage))]
[JsonSerializable(typeof(ResearchError))]
[JsonSerializable(typeof(StrategyBuilderCostSensitivityRequest))]
[JsonSerializable(typeof(StrategyBuilderCostSensitivityResponse))]
[JsonSerializable(typeof(StrategyBuilderProviderSensitivityRequest))]
[JsonSerializable(typeof(StrategyBuilderProviderSensitivityResponse))]
[JsonSerializable(typeof(StrategyBuilderDecisiveDaysRequest))]
[JsonSerializable(typeof(StrategyBuilderDecisiveDaysResponse))]
[JsonSerializable(typeof(StrategyBuilderPeriodRequest))]
[JsonSerializable(typeof(StrategyBuilderPeriodResponse))]
[JsonSerializable(typeof(StrategyBuilderCombinationRequest))]
[JsonSerializable(typeof(StrategyBuilderCombinationResponse))]
[JsonSerializable(typeof(StrategyBuilderPlaceboRequest))]
[JsonSerializable(typeof(StrategyBuilderPlaceboResponse))]
[JsonSerializable(typeof(StrategyBuilderDividendHistory))]
[JsonSerializable(typeof(IReadOnlyList<StrategyBuilderDividendSummary>))]
[JsonSerializable(typeof(StrategyBuilderBarVersionsResponse))]
[JsonSerializable(typeof(StrategyBuilderDividendImportRequest))]
[JsonSerializable(typeof(StrategyBuilderDividendImportResult))]
[JsonSerializable(typeof(StrategyBuilderTrialLedgerFile))]
[JsonSerializable(typeof(StrategyBuilderTrialSummary))]
[JsonSerializable(typeof(StrategyBuilderSweepExperiment))]
[JsonSerializable(typeof(StrategyBuilderSweepExperimentList))]
[JsonSerializable(typeof(StrategyBuilderThesis))]
[JsonSerializable(typeof(StrategyBuilderThesisRevision))]
[JsonSerializable(typeof(StrategyBuilderEvidenceRecord))]
[JsonSerializable(typeof(StrategyBuilderReproductionCheck))]
[JsonSerializable(typeof(StrategyBuilderRecordEvidenceRequest))]
[JsonSerializable(typeof(StrategyBuilderEvidenceResult))]
[JsonSerializable(typeof(StrategyBuilderResearchFile))]
[JsonSerializable(typeof(StrategyBuilderPublication))]
[JsonSerializable(typeof(StrategyBuilderDiscoveryRequest))]
[JsonSerializable(typeof(StrategyBuilderDiscoveryResponse))]
[JsonSerializable(typeof(StrategyBuilderDiscoverySaveRequest))]
[JsonSerializable(typeof(StrategyBuilderDiscoverySavedScreen))]
[JsonSerializable(typeof(IReadOnlyList<StrategyBuilderDiscoverySavedScreen>))]
[JsonSerializable(typeof(StrategyBuilderDiscoverySavedRun))]
[JsonSerializable(typeof(StrategyBuilderDiscoveryMonitorRequest))]
[JsonSerializable(typeof(StrategyBuilderDiscoveryReviewRequest))]
[JsonSerializable(typeof(StrategyBuilderPopulationCreateRequest))]
[JsonSerializable(typeof(StrategyBuilderPopulationMember))]
[JsonSerializable(typeof(StrategyBuilderPopulationSourceCheck))]
[JsonSerializable(typeof(StrategyBuilderResearchPopulation))]
[JsonSerializable(typeof(IReadOnlyList<StrategyBuilderResearchPopulation>))]
[JsonSerializable(typeof(StrategyBuilderPopulationScanRequest))]
[JsonSerializable(typeof(StrategyBuilderPopulationScanResponse))]
[JsonSerializable(typeof(StrategyBuilderPopulationReadinessRequest))]
[JsonSerializable(typeof(StrategyBuilderPopulationReadinessResponse))]
[JsonSerializable(typeof(StrategyBuilderDiscoveryCompareRequest))]
[JsonSerializable(typeof(StrategyBuilderDiscoveryCompareResponse))]
[JsonSerializable(typeof(StrategyBuilderDiscoveryStabilityRequest))]
[JsonSerializable(typeof(StrategyBuilderDiscoveryStabilityResponse))]
[JsonSerializable(typeof(StrategyBuilderDiscoveryPortfolioRequest))]
[JsonSerializable(typeof(StrategyBuilderDiscoveryPortfolioResponse))]
public sealed partial class StrategyBuilderJsonContext : JsonSerializerContext;

/// <summary>Error body of a refused strategy builder request.</summary>
/// <param name="Error">What went wrong, for the operator.</param>
/// <param name="CurrentRevision">On a save conflict, the revision now stored.</param>
public sealed record StrategyBuilderError(string Error, string? CurrentRevision = null);
