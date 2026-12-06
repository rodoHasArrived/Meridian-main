// Strategy Builder endpoints: vocabulary, validation, saved definitions and research backtests
// for strategies described as data. Re-exported through @/lib/api.
import type {
  StrategyBuilderBacktestRequest,
  StrategyBuilderBacktestResponse,
  StrategyBuilderCatalog,
  StrategyBuilderCombinationRequest,
  StrategyBuilderCombinationResponse,
  StrategyBuilderCostSensitivityRequest,
  StrategyBuilderCostSensitivityResponse,
  StrategyBuilderDefinitionSummary,
  StrategyBuilderDividendHistory,
  StrategyBuilderDividendImportRequest,
  StrategyBuilderDividendImportResult,
  StrategyBuilderDividendSummary,
  StrategyBuilderEvidenceRecord,
  StrategyBuilderEvidenceResult,
  StrategyBuilderExample,
  StrategyBuilderPeriodRequest,
  StrategyBuilderPeriodResponse,
  StrategyBuilderRecordEvidenceRequest,
  StrategyBuilderResearchFile,
  StrategyBuilderSaveRequest,
  StrategyBuilderSaveResponse,
  StrategyBuilderSavedDefinition,
  StrategyBuilderSweepRequest,
  StrategyBuilderSweepResponse,
  StrategyBuilderThesis,
  StrategyBuilderValidation,
  StrategyBuilderWalkForwardRequest,
  StrategyBuilderWalkForwardResponse,
  StrategyDefinition
} from "@/types";
import { isApiError } from "@/lib/api-errors";
import {
  STRATEGY_BUILDER_API_ENDPOINTS,
  strategyBuilderDefinitionEndpoint,
  strategyBuilderDividendsEndpoint,
  strategyBuilderEvidenceEndpoint,
  strategyBuilderResearchEndpoint,
  strategyBuilderThesisEndpoint
} from "@/lib/workstation-endpoints";
import { deleteJson, getJson, postJson, putJson, type ApiRequestOptions } from "@/lib/api/http-client";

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
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderBacktestResponse> {
  return postRun<StrategyBuilderBacktestResponse>(STRATEGY_BUILDER_API_ENDPOINTS.runBacktest, request, options);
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
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderSweepResponse> {
  return postRun<StrategyBuilderSweepResponse>(STRATEGY_BUILDER_API_ENDPOINTS.sweep, request, options);
}

export function runStrategyBuilderWalkForward(
  request: StrategyBuilderWalkForwardRequest,
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderWalkForwardResponse> {
  return postRun<StrategyBuilderWalkForwardResponse>(STRATEGY_BUILDER_API_ENDPOINTS.walkForward, request, options);
}

export function runStrategyBuilderCostSensitivity(
  request: StrategyBuilderCostSensitivityRequest,
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderCostSensitivityResponse> {
  return postRun<StrategyBuilderCostSensitivityResponse>(STRATEGY_BUILDER_API_ENDPOINTS.costSensitivity, request, options);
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
