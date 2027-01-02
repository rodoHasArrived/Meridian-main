// Strategy Builder routes and route helpers, split out of workstation-endpoints.ts to keep it under
// the 2,000-line ratchet. Re-exported from there.
import { queryString } from "./endpoint-query-string";
import { UI_API_ROUTES } from "./ui-api-routes.generated";

export const STRATEGY_BUILDER_API_ENDPOINTS = {
  catalog: UI_API_ROUTES.WorkstationStrategyBuilderCatalog,
  examples: UI_API_ROUTES.WorkstationStrategyBuilderExamples,
  validate: UI_API_ROUTES.WorkstationStrategyBuilderValidate,
  definitions: UI_API_ROUTES.WorkstationStrategyBuilderDefinitions,
  definitionById: UI_API_ROUTES.WorkstationStrategyBuilderDefinitionById,
  runBacktest: UI_API_ROUTES.WorkstationStrategyBuilderRunBacktest,
  sweep: UI_API_ROUTES.WorkstationStrategyBuilderSweep,
  walkForward: UI_API_ROUTES.WorkstationStrategyBuilderWalkForward,
  studyRuns: UI_API_ROUTES.WorkstationStrategyBuilderStudyRuns,
  studyRunById: UI_API_ROUTES.WorkstationStrategyBuilderStudyRunById,
  studyRunResult: UI_API_ROUTES.WorkstationStrategyBuilderStudyRunResult,
  studyRunCancel: UI_API_ROUTES.WorkstationStrategyBuilderStudyRunCancel,
  researchProjects: UI_API_ROUTES.WorkstationResearchProjects,
  researchProjectById: UI_API_ROUTES.WorkstationResearchProjectById,
  researchProjectArchive: UI_API_ROUTES.WorkstationResearchProjectArchive,
  researchExperiments: UI_API_ROUTES.WorkstationResearchExperiments,
  researchExperimentById: UI_API_ROUTES.WorkstationResearchExperimentById,
  researchLineage: UI_API_ROUTES.WorkstationResearchLineage,
  researchAttempts: UI_API_ROUTES.WorkstationResearchAttempts,
  researchAttemptById: UI_API_ROUTES.WorkstationResearchAttemptById,
  researchAttemptCancel: UI_API_ROUTES.WorkstationResearchAttemptCancel,
  researchAttemptResult: UI_API_ROUTES.WorkstationResearchAttemptResult,
  costSensitivity: UI_API_ROUTES.WorkstationStrategyBuilderCostSensitivity,
  decisiveDays: UI_API_ROUTES.WorkstationStrategyBuilderDecisiveDays,
  periods: UI_API_ROUTES.WorkstationStrategyBuilderPeriods,
  combination: UI_API_ROUTES.WorkstationStrategyBuilderCombination,
  placebo: UI_API_ROUTES.WorkstationStrategyBuilderPlacebo,
  scanUniverse: UI_API_ROUTES.WorkstationStrategyBuilderScanUniverse,
  scanSignals: UI_API_ROUTES.WorkstationStrategyBuilderScanSignals,
  scanPairs: UI_API_ROUTES.WorkstationStrategyBuilderScanPairs,
  scanSymbols: UI_API_ROUTES.WorkstationStrategyBuilderScanSymbols,
  barVersions: UI_API_ROUTES.WorkstationStrategyBuilderBarVersions,
  savedScans: UI_API_ROUTES.WorkstationStrategyBuilderSavedScans,
  savedScanById: UI_API_ROUTES.WorkstationStrategyBuilderSavedScanById,
  savedScanRun: UI_API_ROUTES.WorkstationStrategyBuilderSavedScanRun,
  dividends: UI_API_ROUTES.WorkstationStrategyBuilderDividends,
  dividendsBySymbol: UI_API_ROUTES.WorkstationStrategyBuilderDividendsBySymbol,
  research: UI_API_ROUTES.WorkstationStrategyBuilderResearch,
  thesis: UI_API_ROUTES.WorkstationStrategyBuilderThesis,
  evidence: UI_API_ROUTES.WorkstationStrategyBuilderEvidence,
  evidenceById: UI_API_ROUTES.WorkstationStrategyBuilderEvidenceById,
  evidenceReproduce: UI_API_ROUTES.WorkstationStrategyBuilderEvidenceReproduce,
  evidenceHistory: UI_API_ROUTES.WorkstationStrategyBuilderEvidenceHistory,
  trials: UI_API_ROUTES.WorkstationStrategyBuilderTrials,
  trialBacktest: UI_API_ROUTES.WorkstationStrategyBuilderTrialBacktest,
  trialSweep: UI_API_ROUTES.WorkstationStrategyBuilderTrialSweep,
  sweepExperiments: UI_API_ROUTES.WorkstationStrategyBuilderSweepExperiments,
  sweepExperimentById: UI_API_ROUTES.WorkstationStrategyBuilderSweepExperimentById,
  discoveryScreen: UI_API_ROUTES.WorkstationStrategyBuilderDiscoveryScreen,
  discoveryCompare: UI_API_ROUTES.WorkstationStrategyBuilderDiscoveryCompare,
  discoverySourceStability: UI_API_ROUTES.WorkstationStrategyBuilderDiscoverySourceStability,
  discoveryPortfolioContext: UI_API_ROUTES.WorkstationStrategyBuilderDiscoveryPortfolioContext,
  discoverySavedScreens: UI_API_ROUTES.WorkstationStrategyBuilderDiscoverySavedScreens,
  discoverySavedScreenById: UI_API_ROUTES.WorkstationStrategyBuilderDiscoverySavedScreenById,
  discoverySavedScreenRun: UI_API_ROUTES.WorkstationStrategyBuilderDiscoverySavedScreenRun,
  discoverySavedScreenMonitor: UI_API_ROUTES.WorkstationStrategyBuilderDiscoverySavedScreenMonitor,
  discoverySavedScreenReview: UI_API_ROUTES.WorkstationStrategyBuilderDiscoverySavedScreenReview,
  populations: UI_API_ROUTES.WorkstationStrategyBuilderPopulations,
  populationById: UI_API_ROUTES.WorkstationStrategyBuilderPopulationById,
  populationScan: UI_API_ROUTES.WorkstationStrategyBuilderPopulationScan,
  populationReadiness: UI_API_ROUTES.WorkstationStrategyBuilderPopulationReadiness
} as const;

/** One saved strategy definition; `revision` names the revision a delete applies to. */
export function strategyBuilderDefinitionEndpoint(definitionId: string, revision?: string): string {
  const path = STRATEGY_BUILDER_API_ENDPOINTS.definitionById.replace("{definitionId}", pathSegment(definitionId, "definitionId"));
  return `${path}${queryString({ revision })}`;
}

/** Everything retained about one saved definition's research, with its readiness review. */
export function strategyBuilderResearchEndpoint(definitionId: string, maxEvidenceAgeDays?: number): string {
  const path = STRATEGY_BUILDER_API_ENDPOINTS.research.replace("{definitionId}", pathSegment(definitionId, "definitionId"));
  return `${path}${queryString({ maxEvidenceAgeDays })}`;
}

export function strategyBuilderThesisEndpoint(definitionId: string): string {
  return STRATEGY_BUILDER_API_ENDPOINTS.thesis.replace("{definitionId}", pathSegment(definitionId, "definitionId"));
}

/** The evidence collection of a definition, one record of it, that record's re-run action, or its run in strategy history. */
export function strategyBuilderEvidenceEndpoint(definitionId: string, evidenceId?: string, action?: "reproduce" | "strategy-run"): string {
  const template = !evidenceId
    ? STRATEGY_BUILDER_API_ENDPOINTS.evidence
    : action === "reproduce" ? STRATEGY_BUILDER_API_ENDPOINTS.evidenceReproduce
    : action === "strategy-run" ? STRATEGY_BUILDER_API_ENDPOINTS.evidenceHistory : STRATEGY_BUILDER_API_ENDPOINTS.evidenceById;
  const path = template.replace("{definitionId}", pathSegment(definitionId, "definitionId"));
  return evidenceId ? path.replace("{evidenceId}", pathSegment(evidenceId, "evidenceId")) : path;
}

/**
 * The count of distinct variants tried on a saved definition, or the counted backtest or sweep
 * that adds to it.
 */
export function strategyBuilderTrialsEndpoint(definitionId: string, action?: "backtest" | "sweep"): string {
  const template = action === "backtest"
    ? STRATEGY_BUILDER_API_ENDPOINTS.trialBacktest
    : action === "sweep" ? STRATEGY_BUILDER_API_ENDPOINTS.trialSweep : STRATEGY_BUILDER_API_ENDPOINTS.trials;
  return template.replace("{definitionId}", pathSegment(definitionId, "definitionId"));
}

/** The sweeps kept for a saved definition, or one of them with every cell. */
export function strategyBuilderSweepExperimentsEndpoint(definitionId: string, experimentId?: string): string {
  const template = experimentId === undefined ? STRATEGY_BUILDER_API_ENDPOINTS.sweepExperiments : STRATEGY_BUILDER_API_ENDPOINTS.sweepExperimentById;
  const path = template.replace("{definitionId}", pathSegment(definitionId, "definitionId"));
  return experimentId === undefined ? path : path.replace("{experimentId}", pathSegment(experimentId, "experimentId"));
}

/** A project, its archive operation or its configurations. */
export function researchProjectEndpoint(projectId: string, part?: "archive" | "experiments"): string {
  const routes = STRATEGY_BUILDER_API_ENDPOINTS;
  const template = part === "archive" ? routes.researchProjectArchive
    : part === "experiments" ? routes.researchExperiments : routes.researchProjectById;
  return template.replace("{projectId}", researchId(projectId));
}

export function researchExperimentEndpoint(projectId: string, experimentId: string, part?: "lineage" | "attempts"): string {
  const routes = STRATEGY_BUILDER_API_ENDPOINTS;
  const template = part === "lineage" ? routes.researchLineage
    : part === "attempts" ? routes.researchAttempts : routes.researchExperimentById;
  return template.replace("{projectId}", researchId(projectId)).replace("{experimentId}", researchId(experimentId));
}

export function researchAttemptEndpoint(projectId: string, experimentId: string, attemptId: string, part?: "cancel" | "result"): string {
  const routes = STRATEGY_BUILDER_API_ENDPOINTS;
  const template = part === "cancel" ? routes.researchAttemptCancel
    : part === "result" ? routes.researchAttemptResult : routes.researchAttemptById;
  return template.replace("{projectId}", researchId(projectId)).replace("{experimentId}", researchId(experimentId))
    .replace("{attemptId}", researchId(attemptId));
}

/** These three identifiers are server-assigned lowercase, unhyphenated values. */
function researchId(id: string): string {
  if (!/^[a-f0-9]{32}$/.test(id)) throw new Error("A valid research identifier is required.");
  return id;
}

/** One background walk-forward study, its result, or its cancel action. */
export function strategyBuilderStudyRunEndpoint(runId: string, part?: "result" | "cancel"): string {
  const template = part === "result" ? STRATEGY_BUILDER_API_ENDPOINTS.studyRunResult
    : part === "cancel" ? STRATEGY_BUILDER_API_ENDPOINTS.studyRunCancel
    : STRATEGY_BUILDER_API_ENDPOINTS.studyRunById;
  return template.replace("{runId}", pathSegment(runId, "runId"));
}

/** The imported dividend history of one symbol. */
export function strategyBuilderDividendsEndpoint(symbol: string): string {
  return STRATEGY_BUILDER_API_ENDPOINTS.dividendsBySymbol.replace("{symbol}", pathSegment(symbol, "symbol"));
}

/** Symbols with stored daily bars between two days (yyyy-MM-dd), for a scan's universe. */
export function strategyBuilderScanSymbolsEndpoint(from: string, to: string): string {
  return `${STRATEGY_BUILDER_API_ENDPOINTS.scanSymbols}${queryString({ from, to })}`;
}

/** Stored daily bars with more than one version, for these symbols and days (yyyy-MM-dd). */
export function strategyBuilderBarVersionsEndpoint(symbols: readonly string[], from: string, to: string, receivedThrough?: string): string {
  return `${STRATEGY_BUILDER_API_ENDPOINTS.barVersions}${queryString({ symbols: symbols.join(","), from, to, receivedThrough })}`;
}

/** One saved scan. */
export function strategyBuilderSavedScanEndpoint(scanId: string): string {
  return STRATEGY_BUILDER_API_ENDPOINTS.savedScanById.replace("{scanId}", pathSegment(scanId, "scanId"));
}

/** Runs a saved scan as of a day (yyyy-MM-dd); today on the server when omitted. */
export function strategyBuilderSavedScanRunEndpoint(scanId: string, asOf?: string): string {
  const path = STRATEGY_BUILDER_API_ENDPOINTS.savedScanRun.replace("{scanId}", pathSegment(scanId, "scanId"));
  return `${path}${queryString({ asOf })}`;
}

/** One saved discovery screen. */
export function strategyBuilderDiscoverySavedScreenEndpoint(screenId: string): string {
  return STRATEGY_BUILDER_API_ENDPOINTS.discoverySavedScreenById.replace("{screenId}", pathSegment(screenId, "screenId"));
}

/** Runs a saved discovery screen as of a day (yyyy-MM-dd); today on the server when omitted. */
export function strategyBuilderDiscoverySavedScreenRunEndpoint(screenId: string, asOf?: string): string {
  const path = STRATEGY_BUILDER_API_ENDPOINTS.discoverySavedScreenRun.replace("{screenId}", pathSegment(screenId, "screenId"));
  return `${path}${queryString({ asOf })}`;
}

/** Turns a saved discovery screen's daily monitoring on or off, or marks its runs reviewed. */
export function strategyBuilderDiscoverySavedScreenActionEndpoint(screenId: string, action: "monitor" | "review"): string {
  const template = action === "monitor"
    ? STRATEGY_BUILDER_API_ENDPOINTS.discoverySavedScreenMonitor
    : STRATEGY_BUILDER_API_ENDPOINTS.discoverySavedScreenReview;
  return template.replace("{screenId}", pathSegment(screenId, "screenId"));
}

/** One research population, or its backtest or readiness action. */
export function strategyBuilderPopulationEndpoint(populationId: string, action?: "scan" | "readiness"): string {
  const template = action === "scan" ? STRATEGY_BUILDER_API_ENDPOINTS.populationScan
    : action === "readiness" ? STRATEGY_BUILDER_API_ENDPOINTS.populationReadiness
    : STRATEGY_BUILDER_API_ENDPOINTS.populationById;
  return template.replace("{populationId}", pathSegment(populationId, "populationId"));
}

function pathSegment(value: string, name: string): string {
  const trimmed = value.trim();
  if (!trimmed) {
    throw new Error(`Cannot build Meridian API endpoint: ${name} is required.`);
  }
  return encodeURIComponent(trimmed);
}
