// Strategy Builder endpoints: vocabulary, validation, saved definitions and research backtests
// for strategies described as data. Re-exported through @/lib/api.
import type {
  StrategyBuilderBarVersions,
  StrategyBuilderBacktestRequest,
  StrategyBuilderBacktestResponse,
  StrategyBuilderCatalog,
  StrategyBuilderCombinationRequest,
  StrategyBuilderCombinationResponse,
  StrategyBuilderCostSensitivityRequest,
  StrategyBuilderCostSensitivityResponse,
  StrategyBuilderDefinitionSummary,
  StrategyBuilderDiscoveryCompareRequest,
  StrategyBuilderDiscoveryCompareResponse,
  StrategyBuilderDiscoveryPortfolioRequest,
  StrategyBuilderDiscoveryPortfolioResponse,
  StrategyBuilderDiscoveryStabilityRequest,
  StrategyBuilderDiscoveryStabilityResponse,
  StrategyBuilderDiscoveryRequest,
  StrategyBuilderDiscoveryResponse,
  StrategyBuilderDiscoverySavedRun,
  StrategyBuilderDiscoverySavedScreen,
  StrategyBuilderDividendHistory,
  StrategyBuilderDividendImportRequest,
  StrategyBuilderDividendImportResult,
  StrategyBuilderDividendSummary,
  StrategyBuilderEvidenceRecord,
  StrategyBuilderEvidenceResult,
  StrategyBuilderExample,
  StrategyBuilderPairStatisticsRequest,
  StrategyBuilderPairStatisticsResponse,
  StrategyBuilderPeriodRequest,
  StrategyBuilderPopulationReadinessRequest,
  StrategyBuilderPopulationReadinessResponse,
  StrategyBuilderPopulationScanRequest,
  StrategyBuilderPopulationScanResponse,
  StrategyBuilderPeriodResponse,
  StrategyBuilderPlaceboRequest,
  StrategyBuilderPlaceboResponse,
  StrategyBuilderDecisiveDaysRequest,
  StrategyBuilderDecisiveDaysResponse,
  StrategyBuilderProviderSensitivityRequest,
  StrategyBuilderProviderSensitivityResponse,
  StrategyBuilderPublication,
  StrategyBuilderRecordEvidenceRequest,
  StrategyBuilderResearchFile,
  StrategyBuilderTrialSummary,
  StrategyBuilderResearchPopulation,
  StrategyBuilderSaveRequest,
  StrategyBuilderSaveResponse,
  StrategyBuilderSaveScanRequest,
  StrategyBuilderSavedDefinition,
  StrategyBuilderSavedScan,
  StrategyBuilderSavedScanRun,
  StrategyBuilderSignalScanRequest,
  StrategyBuilderSignalScanResponse,
  StrategyBuilderSweepRequest,
  StrategyBuilderSweepExperiment,
  StrategyBuilderSweepExperimentList,
  StrategyBuilderSweepResponse,
  StrategyBuilderThesis,
  StrategyBuilderUniverseScanRequest,
  StrategyBuilderUniverseScanResponse,
  StrategyBuilderValidation,
  StrategyBuilderWalkForwardRequest,
  StrategyBuilderWalkForwardResponse,
  StrategyDefinition
} from "@/types";
import { isApiError } from "@/lib/api-errors";
import {
  STRATEGY_BUILDER_API_ENDPOINTS,
  strategyBuilderDefinitionEndpoint,
  strategyBuilderDiscoverySavedScreenActionEndpoint,
  strategyBuilderDiscoverySavedScreenEndpoint,
  strategyBuilderDiscoverySavedScreenRunEndpoint,
  strategyBuilderDividendsEndpoint,
  strategyBuilderPopulationEndpoint,
  strategyBuilderEvidenceEndpoint,
  strategyBuilderResearchEndpoint,
  strategyBuilderBarVersionsEndpoint,
  strategyBuilderSavedScanEndpoint,
  strategyBuilderSavedScanRunEndpoint,
  strategyBuilderScanSymbolsEndpoint,
  strategyBuilderSweepExperimentsEndpoint,
  strategyBuilderThesisEndpoint,
  strategyBuilderTrialsEndpoint
} from "@/lib/workstation-endpoints.strategy-builder";
import { deleteJson, getJson, postJson, putJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export function getStrategyBuilderCatalog(options: ApiRequestOptions = {}) {
  return getJson<StrategyBuilderCatalog>(STRATEGY_BUILDER_API_ENDPOINTS.catalog, options);
}

export function getStrategyBuilderExamples(options: ApiRequestOptions = {}) {
  return getJson<StrategyBuilderExample[]>(STRATEGY_BUILDER_API_ENDPOINTS.examples, options);
}

/** Returns findings for any definition; the service answers 200 even when there are errors. */
export function validateStrategyBuilderDefinition(definition: StrategyDefinition, options: ApiRequestOptions = {}) {
  return postJson<StrategyBuilderValidation>(STRATEGY_BUILDER_API_ENDPOINTS.validate, definition, options);
}

export function getStrategyBuilderDefinitions(options: ApiRequestOptions = {}) {
  return getJson<StrategyBuilderDefinitionSummary[]>(STRATEGY_BUILDER_API_ENDPOINTS.definitions, options);
}

export function getStrategyBuilderDefinition(definitionId: string, options: ApiRequestOptions = {}) {
  return getJson<StrategyBuilderSavedDefinition>(strategyBuilderDefinitionEndpoint(definitionId), options);
}

/**
 * Saves a definition. A 409 (the saved revision moved on, or the identifier is taken) rejects
 * with an `ApiError`; read it with {@link readStrategyBuilderSaveConflict}.
 */
export function saveStrategyBuilderDefinition(request: StrategyBuilderSaveRequest, options: ApiRequestOptions = {}) {
  return postJson<StrategyBuilderSaveResponse>(STRATEGY_BUILDER_API_ENDPOINTS.definitions, request, options);
}

export async function deleteStrategyBuilderDefinition(definitionId: string, revision: string, options: ApiRequestOptions = {}) {
  await deleteJson<null>(strategyBuilderDefinitionEndpoint(definitionId, revision), options);
}

/**
 * Runs a research backtest. The service answers 400 with the ordinary response shape when the
 * run did not happen (definition not runnable, no stored bars, ...); that body is returned, not
 * thrown, so the caller renders its `validation` and `error`. Any other failure rejects.
 */
export function runStrategyBuilderBacktest(
  request: StrategyBuilderBacktestRequest,
  options: CountedRunOptions = {}
): Promise<StrategyBuilderBacktestResponse> {
  return postCountedRun<StrategyBuilderBacktestResponse>(STRATEGY_BUILDER_API_ENDPOINTS.runBacktest, "backtest", request, options);
}

/**
 * `countFor` names the saved definition a run is a variant of. The run then goes through the
 * counted route, which tallies the distinct variants tried so a later sweep allows for them.
 */
export interface CountedRunOptions extends ApiRequestOptions {
  countFor?: string | null;
}

/** How many distinct variants have been run against a saved definition. Rejects with a 404 `ApiError` when it is not saved. */
export function getStrategyBuilderTrials(definitionId: string, options: ApiRequestOptions = {}) {
  return getJson<StrategyBuilderTrialSummary>(strategyBuilderTrialsEndpoint(definitionId), options);
}

/**
 * Posts a run through the counted route when it belongs to a saved definition. When the service
 * answers that the definition is no longer saved (deleted elsewhere), the research is run
 * uncounted instead of being refused; the count beside the sweep then says counting has stopped.
 */
async function postCountedRun<T>(
  path: string,
  action: "backtest" | "sweep",
  request: unknown,
  { countFor, ...options }: CountedRunOptions
): Promise<T> {
  if (!countFor) return postRun<T>(path, request, options);
  try {
    return await postRun<T>(strategyBuilderTrialsEndpoint(countFor, action), request, options);
  } catch (error) {
    if (isSavedDefinitionMissing(error)) return postRun<T>(path, request, options);
    throw error;
  }
}

/**
 * True only for the counted routes' own "definition not found" answer. Any other 404 (a route
 * the host does not serve, a proxy fault) is a failure to report, not a reason to stop counting
 * without saying so.
 */
export function isSavedDefinitionMissing(error: unknown): boolean {
  if (!isApiError(error) || error.status !== 404) return false;
  const message = parseObject(error.responseBody)?.error;
  return typeof message === "string" && message.startsWith("The strategy definition was not found");
}

/** The response body of a backtest the service declined to run, or null for any other failure. */
export function readStrategyBuilderBacktestRefusal(error: unknown): StrategyBuilderBacktestResponse | null {
  return readRunRefusal<StrategyBuilderBacktestResponse>(error);
}

/**
 * Research studies rerun the posted backtest many times in memory. Like a single backtest, a
 * study the service declined (400 in the ordinary response shape, with `error` and `validation`)
 * is returned, not thrown; any other failure rejects.
 */
export function runStrategyBuilderSweep(
  request: StrategyBuilderSweepRequest,
  options: CountedRunOptions = {}
): Promise<StrategyBuilderSweepResponse> {
  return postCountedRun<StrategyBuilderSweepResponse>(STRATEGY_BUILDER_API_ENDPOINTS.sweep, "sweep", request, options);
}

/** The sweeps kept for a saved definition, newest first. Rejects with a 404 `ApiError` when the scope has neither the definition nor any sweep for it. */
export function getStrategyBuilderSweepExperiments(definitionId: string, options: ApiRequestOptions = {}) {
  return getJson<StrategyBuilderSweepExperimentList>(strategyBuilderSweepExperimentsEndpoint(definitionId), options);
}

/** One kept sweep with every cell and its assessments, as the sweep computed them. */
export function getStrategyBuilderSweepExperiment(definitionId: string, experimentId: string, options: ApiRequestOptions = {}) {
  return getJson<StrategyBuilderSweepExperiment>(strategyBuilderSweepExperimentsEndpoint(definitionId, experimentId), options);
}

export function runStrategyBuilderWalkForward(
  request: StrategyBuilderWalkForwardRequest,
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderWalkForwardResponse> {
  return postRun<StrategyBuilderWalkForwardResponse>(STRATEGY_BUILDER_API_ENDPOINTS.walkForward, request, options);
}

/** Reruns the backtest on each stored source's bars alone and compares the runs. */
export function runStrategyBuilderProviderSensitivity(
  request: StrategyBuilderProviderSensitivityRequest,
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderProviderSensitivityResponse> {
  return postRun<StrategyBuilderProviderSensitivityResponse>(UI_API_ROUTES.WorkstationStrategyBuilderProviderSensitivity, request, options);
}

/** Reruns one source's backtest once per disputed day, reading that day from another source. */
export function runStrategyBuilderDecisiveDays(
  request: StrategyBuilderDecisiveDaysRequest,
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderDecisiveDaysResponse> {
  return postRun<StrategyBuilderDecisiveDaysResponse>(STRATEGY_BUILDER_API_ENDPOINTS.decisiveDays, request, options);
}

export function runStrategyBuilderCostSensitivity(
  request: StrategyBuilderCostSensitivityRequest,
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderCostSensitivityResponse> {
  return postRun<StrategyBuilderCostSensitivityResponse>(STRATEGY_BUILDER_API_ENDPOINTS.costSensitivity, request, options);
}

/**
 * Scans try the posted definition on many candidates. Like a study, a scan the service declined
 * (400 in the ordinary response shape) is returned, not thrown; any other failure rejects.
 */
export function runStrategyBuilderUniverseScan(
  request: StrategyBuilderUniverseScanRequest,
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderUniverseScanResponse> {
  return postRun<StrategyBuilderUniverseScanResponse>(STRATEGY_BUILDER_API_ENDPOINTS.scanUniverse, request, options);
}

export function runStrategyBuilderSignalScan(
  request: StrategyBuilderSignalScanRequest,
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderSignalScanResponse> {
  return postRun<StrategyBuilderSignalScanResponse>(STRATEGY_BUILDER_API_ENDPOINTS.scanSignals, request, options);
}

/**
 * Pair statistics carry no validation, so a refusal is a 400 whose body has only `error`; it is
 * returned as `{ error }` for the caller to render. Any other failure rejects.
 */
export async function runStrategyBuilderPairStatistics(
  request: StrategyBuilderPairStatisticsRequest,
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderPairStatisticsResponse> {
  try {
    return await postJson<StrategyBuilderPairStatisticsResponse>(STRATEGY_BUILDER_API_ENDPOINTS.scanPairs, request, options);
  } catch (error) {
    if (isApiError(error) && error.status === 400) {
      const body = parseObject(error.responseBody);
      if (typeof body?.error === "string" && body.error.trim()) return { error: body.error.trim() };
    }
    throw error;
  }
}

/** Symbols with stored daily bars between two days (yyyy-MM-dd), in order. */
export function getStrategyBuilderScanSymbols(from: string, to: string, options: ApiRequestOptions = {}) {
  return getJson<string[]>(strategyBuilderScanSymbolsEndpoint(from, to), options);
}

/** Sessions a source reported again with different values, and the version a run would read. */
export function getStrategyBuilderBarVersions(
  symbols: readonly string[], from: string, to: string, receivedThrough?: string, options: ApiRequestOptions = {}
) {
  return getJson<StrategyBuilderBarVersions>(strategyBuilderBarVersionsEndpoint(symbols, from, to, receivedThrough), options);
}

export function getStrategyBuilderSavedScans(options: ApiRequestOptions = {}) {
  return getJson<StrategyBuilderSavedScan[]>(STRATEGY_BUILDER_API_ENDPOINTS.savedScans, options);
}

export function saveStrategyBuilderScan(request: StrategyBuilderSaveScanRequest, options: ApiRequestOptions = {}) {
  return postJson<StrategyBuilderSavedScan>(STRATEGY_BUILDER_API_ENDPOINTS.savedScans, request, options);
}

/** Runs a saved scan now, as of `asOf` (today on the server when omitted), and records the run. */
export function runStrategyBuilderSavedScan(scanId: string, asOf?: string, options: ApiRequestOptions = {}) {
  return postJson<StrategyBuilderSavedScanRun>(strategyBuilderSavedScanRunEndpoint(scanId, asOf), undefined, options);
}

export async function deleteStrategyBuilderSavedScan(scanId: string, options: ApiRequestOptions = {}) {
  await deleteJson<null>(strategyBuilderSavedScanEndpoint(scanId), options);
}

/** Splits one backtest's result by calendar period. */
export function runStrategyBuilderPeriods(
  request: StrategyBuilderPeriodRequest,
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderPeriodResponse> {
  return postRun<StrategyBuilderPeriodResponse>(STRATEGY_BUILDER_API_ENDPOINTS.periods, request, options);
}

/** Runs several definitions on their own capital and adds them day by day. */
export function runStrategyBuilderCombination(
  request: StrategyBuilderCombinationRequest,
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderCombinationResponse> {
  return postRun<StrategyBuilderCombinationResponse>(STRATEGY_BUILDER_API_ENDPOINTS.combination, request, options);
}

/** Compares one backtest's entry dates with random ones. Records nothing. */
export function runStrategyBuilderPlacebo(
  request: StrategyBuilderPlaceboRequest,
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderPlaceboResponse> {
  return postRun<StrategyBuilderPlaceboResponse>(STRATEGY_BUILDER_API_ENDPOINTS.placebo, request, options);
}

export function getStrategyBuilderDividends(options: ApiRequestOptions = {}) {
  return getJson<StrategyBuilderDividendSummary[]>(STRATEGY_BUILDER_API_ENDPOINTS.dividends, options);
}

/** Rejects with a 404 `ApiError` when no history is recorded for the symbol. */
export function getStrategyBuilderDividendHistory(symbol: string, options: ApiRequestOptions = {}) {
  return getJson<StrategyBuilderDividendHistory>(strategyBuilderDividendsEndpoint(symbol), options);
}

/**
 * Replaces a symbol's dividend history. A refused import (400 carrying `errors`) is returned, not
 * thrown, so the caller can list every problem; any other failure rejects.
 */
export async function importStrategyBuilderDividends(
  symbol: string,
  request: StrategyBuilderDividendImportRequest,
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderDividendImportResult> {
  try {
    return await putJson<StrategyBuilderDividendImportResult>(strategyBuilderDividendsEndpoint(symbol), request, options);
  } catch (error) {
    const refused = readStrategyBuilderDividendImportRefusal(error);
    if (refused) return refused;
    throw error;
  }
}

/** The body of an import the service refused, or null for any other failure. */
export function readStrategyBuilderDividendImportRefusal(error: unknown): StrategyBuilderDividendImportResult | null {
  if (!isApiError(error) || error.status !== 400) return null;
  const body = parseObject(error.responseBody);
  if (!body || !Array.isArray(body.errors)) return null;
  return { history: null, errors: body.errors.filter((entry): entry is string => typeof entry === "string") };
}

export async function deleteStrategyBuilderDividends(symbol: string, options: ApiRequestOptions = {}) {
  await deleteJson<null>(strategyBuilderDividendsEndpoint(symbol), options);
}

/** Rejects with a 404 `ApiError` when the scope has neither the definition nor any research for it. */
export function getStrategyBuilderResearch(definitionId: string, maxEvidenceAgeDays?: number, options: ApiRequestOptions = {}) {
  return getJson<StrategyBuilderResearchFile>(strategyBuilderResearchEndpoint(definitionId, maxEvidenceAgeDays), options);
}

/** One retained record with the definition it was run on. */
export function getStrategyBuilderEvidence(definitionId: string, evidenceId: string, options: ApiRequestOptions = {}) {
  return getJson<StrategyBuilderEvidenceRecord>(strategyBuilderEvidenceEndpoint(definitionId, evidenceId), options);
}

/**
 * Records the thesis behind a saved definition. Like the other research writes, a request the
 * service declined (400, 404 or 409 carrying a `status` and `error`) is returned, not thrown, so
 * the caller shows the reason; any other failure rejects.
 */
export function saveStrategyBuilderThesis(
  definitionId: string, thesis: StrategyBuilderThesis, options: ApiRequestOptions = {}
): Promise<StrategyBuilderEvidenceResult> {
  return evidenceWrite(() => putJson<StrategyBuilderEvidenceResult>(strategyBuilderThesisEndpoint(definitionId), thesis, options));
}

/** Has the server run research on the saved definition and keep it. The request must not carry a definition. */
export function recordStrategyBuilderEvidence(
  definitionId: string, request: StrategyBuilderRecordEvidenceRequest, options: ApiRequestOptions = {}
): Promise<StrategyBuilderEvidenceResult> {
  return evidenceWrite(() => postJson<StrategyBuilderEvidenceResult>(strategyBuilderEvidenceEndpoint(definitionId), request, options));
}

/** Runs a retained backtest again and records whether the result was the same. */
export function reproduceStrategyBuilderEvidence(
  definitionId: string, evidenceId: string, options: ApiRequestOptions = {}
): Promise<StrategyBuilderEvidenceResult> {
  return evidenceWrite(() => postJson<StrategyBuilderEvidenceResult>(
    strategyBuilderEvidenceEndpoint(definitionId, evidenceId, "reproduce"), undefined, options));
}

/** Whether a recorded backtest is in strategy history or can be added, with the facts to weigh first. */
export function getStrategyBuilderPublication(definitionId: string, evidenceId: string, options: ApiRequestOptions = {}) {
  return getJson<StrategyBuilderPublication>(strategyBuilderEvidenceEndpoint(definitionId, evidenceId, "strategy-run"), options);
}

/** Runs a recorded backtest again and, when it matches, adds it to strategy history. A refusal (404 or 409) is returned, not thrown. */
export async function publishStrategyBuilderEvidence(
  definitionId: string, evidenceId: string, options: ApiRequestOptions = {}
): Promise<StrategyBuilderPublication> {
  try {
    return await postJson<StrategyBuilderPublication>(strategyBuilderEvidenceEndpoint(definitionId, evidenceId, "strategy-run"), undefined, options);
  } catch (error) {
    const body = isApiError(error) && (error.status === 404 || error.status === 409) ? parseObject(error.responseBody) : null;
    if (body && (body.status === "Blocked" || body.status === "NotFound")) return body as unknown as StrategyBuilderPublication;
    throw error;
  }
}

async function evidenceWrite(send: () => Promise<StrategyBuilderEvidenceResult>): Promise<StrategyBuilderEvidenceResult> {
  try {
    return await send();
  } catch (error) {
    const refused = readStrategyBuilderEvidenceRefusal(error);
    if (refused) return refused;
    throw error;
  }
}

const EVIDENCE_REFUSALS = new Set(["NotFound", "RevisionConflict", "Refused", "LimitReached"]);

/** The body of a research write the service declined (400, 404 or 409), or null for any other failure. */
export function readStrategyBuilderEvidenceRefusal(error: unknown): StrategyBuilderEvidenceResult | null {
  if (!isApiError(error) || ![400, 404, 409].includes(error.status)) return null;
  const body = parseObject(error.responseBody);
  if (!body || typeof body.status !== "string" || !EVIDENCE_REFUSALS.has(body.status)) return null;
  return {
    status: body.status as StrategyBuilderEvidenceResult["status"],
    error: typeof body.error === "string" && body.error.trim() ? body.error.trim() : error.message,
    currentRevision: typeof body.currentRevision === "string" && body.currentRevision ? body.currentRevision : null
  };
}

// --- Discovery ---

/** Screens stored instruments. A refused screen (400) answers in its ordinary shape, with `error` set. */
export function runStrategyBuilderDiscoveryScreen(request: StrategyBuilderDiscoveryRequest, options: ApiRequestOptions = {}) {
  return postDiscovery<StrategyBuilderDiscoveryResponse>(STRATEGY_BUILDER_API_ENDPOINTS.discoveryScreen, request, options);
}

export function compareStrategyBuilderDiscoveryCandidates(request: StrategyBuilderDiscoveryCompareRequest, options: ApiRequestOptions = {}) {
  return postDiscovery<StrategyBuilderDiscoveryCompareResponse>(STRATEGY_BUILDER_API_ENDPOINTS.discoveryCompare, request, options);
}

/** Screens once per stored source. A refused check (400) answers in its ordinary shape, with `error` set. */
export function checkStrategyBuilderDiscoverySourceStability(request: StrategyBuilderDiscoveryStabilityRequest, options: ApiRequestOptions = {}) {
  return postDiscovery<StrategyBuilderDiscoveryStabilityResponse>(STRATEGY_BUILDER_API_ENDPOINTS.discoverySourceStability, request, options);
}

/** Relates candidates to the caller's current holdings; needs trade-read permission (403 otherwise). */
export function getStrategyBuilderDiscoveryPortfolioContext(request: StrategyBuilderDiscoveryPortfolioRequest, options: ApiRequestOptions = {}) {
  return postDiscovery<StrategyBuilderDiscoveryPortfolioResponse>(STRATEGY_BUILDER_API_ENDPOINTS.discoveryPortfolioContext, request, options);
}

export function getStrategyBuilderDiscoverySavedScreens(options: ApiRequestOptions = {}) {
  return getJson<StrategyBuilderDiscoverySavedScreen[]>(STRATEGY_BUILDER_API_ENDPOINTS.discoverySavedScreens, options);
}

export function saveStrategyBuilderDiscoveryScreen(name: string, screen: StrategyBuilderDiscoveryRequest, options: ApiRequestOptions = {}) {
  return postJson<StrategyBuilderDiscoverySavedScreen>(STRATEGY_BUILDER_API_ENDPOINTS.discoverySavedScreens, { name, screen }, options);
}

export function runStrategyBuilderDiscoverySavedScreen(screenId: string, asOf?: string, options: ApiRequestOptions = {}) {
  return postJson<StrategyBuilderDiscoverySavedRun>(strategyBuilderDiscoverySavedScreenRunEndpoint(screenId, asOf), null, options);
}

/** Turns daily monitoring on or off. The monitor reruns the screen and records changes; it never orders anything. */
export function setStrategyBuilderDiscoveryMonitor(screenId: string, enabled: boolean, options: ApiRequestOptions = {}) {
  return postJson<StrategyBuilderDiscoverySavedScreen>(strategyBuilderDiscoverySavedScreenActionEndpoint(screenId, "monitor"), { enabled }, options);
}

/** Marks runs up to `through` (the newest run seen) as reviewed; later runs stay unreviewed. */
export function reviewStrategyBuilderDiscoveryScreenRuns(screenId: string, through?: string, options: ApiRequestOptions = {}) {
  return postJson<StrategyBuilderDiscoverySavedScreen>(strategyBuilderDiscoverySavedScreenActionEndpoint(screenId, "review"), { through: through ?? null }, options);
}

export async function deleteStrategyBuilderDiscoverySavedScreen(screenId: string, options: ApiRequestOptions = {}) {
  await deleteJson<null>(strategyBuilderDiscoverySavedScreenEndpoint(screenId), options);
}

export function getStrategyBuilderPopulations(options: ApiRequestOptions = {}) {
  return getJson<StrategyBuilderResearchPopulation[]>(STRATEGY_BUILDER_API_ENDPOINTS.populations, options);
}

/** Freezes the screen's shortlist, screened again on the server, as a research population. */
export function createStrategyBuilderPopulation(
  name: string,
  screen: StrategyBuilderDiscoveryRequest,
  options: ApiRequestOptions & { crossCheckSources?: boolean; sources?: string[] } = {}
) {
  const { crossCheckSources = false, sources, ...request } = options;
  return postJson<StrategyBuilderResearchPopulation>(
    STRATEGY_BUILDER_API_ENDPOINTS.populations,
    { name, screen, crossCheckSources, ...(crossCheckSources && sources && sources.length > 0 ? { sources } : {}) },
    request);
}

/** Checks each member's stored history against a research window; reads only. */
export function checkStrategyBuilderPopulationReadiness(populationId: string, request: StrategyBuilderPopulationReadinessRequest, options: ApiRequestOptions = {}) {
  return postDiscovery<StrategyBuilderPopulationReadinessResponse>(strategyBuilderPopulationEndpoint(populationId, "readiness"), request, options);
}

export function scanStrategyBuilderPopulation(populationId: string, request: StrategyBuilderPopulationScanRequest, options: ApiRequestOptions = {}) {
  return postDiscovery<StrategyBuilderPopulationScanResponse>(strategyBuilderPopulationEndpoint(populationId, "scan"), request, options);
}

/** A 400 from a discovery route carries the ordinary response shape with its reason; anything else is an error. */
async function postDiscovery<T>(path: string, request: unknown, options: ApiRequestOptions): Promise<T> {
  try {
    return await postJson<T>(path, request, options);
  } catch (error) {
    if (isApiError(error) && error.status === 400 && error.responseBody) {
      try {
        const body = JSON.parse(error.responseBody) as T & { error?: string | null; scan?: unknown };
        if (body && (typeof body.error === "string" || body.scan)) return body;
      } catch {
        // Not the response shape: report the error as it came.
      }
    }
    throw error;
  }
}

async function postRun<T>(path: string, request: unknown, options: ApiRequestOptions): Promise<T> {
  try {
    return await postJson<T>(path, request, options);
  } catch (error) {
    const refused = readRunRefusal<T>(error);
    if (refused) return refused;
    throw error;
  }
}

/** A 400 whose body carries a `validation` is a run or study the service declined, in its ordinary shape. */
function readRunRefusal<T>(error: unknown): T | null {
  if (!isApiError(error) || error.status !== 400) return null;
  const body = parseObject(error.responseBody);
  const validation = body?.validation;
  if (!isRecord(validation) || typeof validation.isRunnable !== "boolean" || !Array.isArray(validation.diagnostics)) {
    return null;
  }
  return body as unknown as T;
}

export interface StrategyBuilderSaveConflict {
  message: string;
  /** Revision now stored; null when the definition no longer exists or the body did not say. */
  currentRevision: string | null;
}

/** The conflict a save or delete was refused with (409), or null for any other failure. */
export function readStrategyBuilderSaveConflict(error: unknown): StrategyBuilderSaveConflict | null {
  if (!isApiError(error) || error.status !== 409) return null;
  const body = parseObject(error.responseBody);
  return {
    message: typeof body?.error === "string" && body.error.trim() ? body.error.trim() : error.message,
    currentRevision: typeof body?.currentRevision === "string" && body.currentRevision ? body.currentRevision : null
  };
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function parseObject(text: string | null): Record<string, unknown> | null {
  if (!text) return null;
  try {
    const parsed: unknown = JSON.parse(text);
    return isRecord(parsed) ? parsed : null;
  } catch {
    return null;
  }
}
