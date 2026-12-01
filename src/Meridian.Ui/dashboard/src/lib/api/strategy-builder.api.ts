// Strategy Builder endpoints: vocabulary, validation, saved definitions and research backtests
// for strategies described as data. Re-exported through @/lib/api.
import type {
  StrategyBuilderBacktestRequest,
  StrategyBuilderBacktestResponse,
  StrategyBuilderCatalog,
  StrategyBuilderDefinitionSummary,
  StrategyBuilderExample,
  StrategyBuilderSaveRequest,
  StrategyBuilderSaveResponse,
  StrategyBuilderSavedDefinition,
  StrategyBuilderValidation,
  StrategyDefinition
} from "@/types";
import { isApiError } from "@/lib/api-errors";
import { STRATEGY_BUILDER_API_ENDPOINTS, strategyBuilderDefinitionEndpoint } from "@/lib/workstation-endpoints";
import { deleteJson, getJson, postJson, type ApiRequestOptions } from "@/lib/api/http-client";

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
export async function runStrategyBuilderBacktest(
  request: StrategyBuilderBacktestRequest,
  options: ApiRequestOptions = {}
): Promise<StrategyBuilderBacktestResponse> {
  try {
    return await postJson<StrategyBuilderBacktestResponse>(STRATEGY_BUILDER_API_ENDPOINTS.runBacktest, request, options);
  } catch (error) {
    const refused = readStrategyBuilderBacktestRefusal(error);
    if (refused) return refused;
    throw error;
  }
}

/** The response body of a backtest the service declined to run, or null for any other failure. */
export function readStrategyBuilderBacktestRefusal(error: unknown): StrategyBuilderBacktestResponse | null {
  if (!isApiError(error) || error.status !== 400) return null;
  const body = parseObject(error.responseBody);
  const validation = body?.validation;
  if (!isRecord(validation) || typeof validation.isRunnable !== "boolean" || !Array.isArray(validation.diagnostics)) {
    return null;
  }
  return body as unknown as StrategyBuilderBacktestResponse;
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
