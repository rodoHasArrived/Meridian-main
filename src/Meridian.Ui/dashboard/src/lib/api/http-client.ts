// Shared HTTP transport for the workstation API client: JSON/blob/form requests, mutation headers,
// error mapping, and development-fixture fallback. Re-exported publicly through @/lib/api.
import { ApiResponseFormatError, createApiErrorFromResponseBody, isAbortError } from "@/lib/api-errors";

export const developmentFixtureHeader = "x-meridian-dev-fixture";

export const developmentScenarioHeader = "x-meridian-scenario";

const csrfCookieName = "mdc-csrf";

const csrfHeaderName = "X-CSRF-Token";

export interface ApiRequestOptions {
  signal?: AbortSignal;
  /** Disable development fixtures for authoritative or security-sensitive read paths. */
  allowDevelopmentFallback?: boolean;
  /** Evidence reads require a direct, uncached HTTP 200 with a complete, non-null body. */
  requireCompleteResponse?: boolean;
}

/** Readers that need original JSON tokens opt into a response decoder. */
type JsonReadOptions<T> = ApiRequestOptions & { decodeJson?: (body: string) => T };

let developmentFixtureUsage = false;

export function resetDevelopmentFixtureUsage() {
  developmentFixtureUsage = false;
}

export function hasDevelopmentFixtureUsage() {
  return developmentFixtureUsage;
}

export async function getJson<T>(path: string, options: JsonReadOptions<T> = {}): Promise<T> {
  const response = await fetch(path, {
    signal: options.signal,
    ...evidenceRequest(options),
    headers: {
      Accept: "application/json"
    }
  });

  if (!response.ok) {
    const fixture = options.requireCompleteResponse || options.allowDevelopmentFallback === false || response.headers?.has?.(developmentScenarioHeader)
      ? undefined
      : await getDevelopmentFallback<T>(path, response.status);
    if (fixture !== undefined) {
      markDevelopmentFixtureUsage();
      return fixture;
    }

    throw await buildApiError(path, response);
  }

  checkEvidenceResponse(path, response, options);
  const fixtureResponse = response.headers?.get?.(developmentFixtureHeader) === "true";
  if (fixtureResponse) {
    markDevelopmentFixtureUsage();
  }

  const result = await readJsonResponse<T>(path, response, options.decodeJson);
  if (options.requireCompleteResponse && result == null) {
    throw new ApiResponseFormatError(path, new Error("The service returned no evidence."));
  }
  return result;
}

function evidenceRequest(options: ApiRequestOptions) {
  return options.requireCompleteResponse ? { cache: "no-store", redirect: "error" } as const : {};
}

function checkEvidenceResponse(path: string, response: Response, options: ApiRequestOptions) {
  if (options.requireCompleteResponse && (response.status !== 200 || response.redirected ||
    response.headers?.get?.(developmentFixtureHeader) === "true" || response.headers?.has?.("content-range"))) {
    throw new ApiResponseFormatError(path, new Error("Expected a complete response from the service."));
  }
}

const developmentFallbackStatuses = new Set([404, 500, 502, 503, 504]);

async function getDevelopmentFallback<T>(path: string, status: number): Promise<T | undefined> {
  if (!import.meta.env.DEV || import.meta.env.VITE_MERIDIAN_DEV_MODE || !developmentFallbackStatuses.has(status)) {
    return undefined;
  }

  const { resolveDevFixture } = await import("@/lib/dev-fixtures");
  const fixture = resolveDevFixture<T>(path);
  if (fixture !== undefined) {
    // Keep this loud: without it a developer can work for hours against a broken endpoint
    // while fixtures silently stand in for real backend failures.
    console.warn(
      `[dev-fixture] Backend request failed with ${status} for ${path}; serving development fixture data instead. ` +
        "Responses on this screen do not reflect the live backend."
    );
  }

  return fixture;
}

export function markDevelopmentFixtureUsage() {
  developmentFixtureUsage = true;
}

export type PostOptions = ApiRequestOptions & {
  previewRevision?: string;
  /** Retry identity for commands whose body carries no metadata envelope. */
  commandId?: string;
};

export async function postJson<T>(path: string, body?: unknown, options: PostOptions = {}): Promise<T> {
  return postJsonDocument<T>(path, body !== undefined ? JSON.stringify(body) : undefined, options);
}

/** Preserves the source JSON so the server can detect duplicate fields. */
export async function postJsonDocument<T>(path: string, body: string | undefined, options: PostOptions = {}): Promise<T> {
  return readJsonResponse<T>(path, await postDocument(path, body, options));
}

/** Preserve transport acceptance independently of the business outcome in the receipt. */
export async function postReceipt<T extends object>(path: string, request: unknown): Promise<T & { httpStatus: number }> {
  const response = await postDocument(path, JSON.stringify(request), {});
  const receipt = await readJsonResponse<T>(path, response);
  if (!receipt || typeof receipt !== "object" || Array.isArray(receipt)) {
    throw new ApiResponseFormatError(path, new Error("Expected a command receipt."));
  }
  return { ...receipt, httpStatus: response.status };
}

async function postDocument(path: string, body: string | undefined, options: PostOptions): Promise<Response> {
  const response = await fetch(path, {
    method: "POST",
    signal: options.signal,
    ...evidenceRequest(options),
    headers: {
      ...buildMutationHeaders(),
      ...(options.previewRevision ? { "X-Meridian-Preview-Revision": options.previewRevision } : {}),
      ...(options.commandId ? { "X-Command-Id": options.commandId } : {})
    },
    body
  });

  if (!response.ok) {
    throw await buildApiError(path, response);
  }

  checkEvidenceResponse(path, response, options);
  return response;
}

export async function postFormData<T>(path: string, formData: FormData, options: ApiRequestOptions = {}): Promise<T> {
  const response = await fetch(path, {
    method: "POST",
    signal: options.signal,
    headers: buildMultipartMutationHeaders(),
    body: formData
  });

  if (!response.ok) {
    throw await buildApiError(path, response);
  }

  return readJsonResponse<T>(path, response);
}

/**
 * Send a file's exact bytes as the request body (no multipart envelope) with the same login and
 * CSRF transport as JSON commands, for endpoints that hash and retain the source bytes.
 */
export async function apiPostFileBody<T>(path: string, body: Blob, options: JsonReadOptions<T> = {}): Promise<T> {
  const response = await fetch(path, {
    method: "POST",
    signal: options.signal,
    ...evidenceRequest(options),
    headers: { ...buildMultipartMutationHeaders(), "Content-Type": "application/octet-stream" },
    body
  });

  if (!response.ok) {
    throw await buildApiError(path, response);
  }

  checkEvidenceResponse(path, response, options);
  return readJsonResponse<T>(path, response, options.decodeJson);
}

export function apiGetJson<T>(path: string, options: JsonReadOptions<T> = {}): Promise<T> {
  return getJson<T>(path, options);
}

/** Retain authoritative artifact bytes without JSON number conversion or fixture fallback. */
export async function apiGetBlob(path: string, options: ApiRequestOptions = {}): Promise<Blob> {
  const response = await fetch(path, {
    signal: options.signal,
    ...evidenceRequest(options),
    headers: { Accept: "application/json" }
  });
  if (!response.ok) {
    throw await buildApiError(path, response);
  }
  checkEvidenceResponse(path, response, options);
  return response.blob();
}

/** Preserve authoritative artifact bytes using the same login and CSRF transport as JSON commands. */
export async function apiPostBlob(path: string, body: unknown, options: ApiRequestOptions = {}): Promise<Blob> {
  const response = await fetch(path, {
    method: "POST", signal: options.signal, headers: buildMutationHeaders(), body: JSON.stringify(body)
  });
  if (!response.ok) throw await buildApiError(path, response);
  return response.blob();
}

export function apiPostJson<T>(path: string, body?: unknown, options: ApiRequestOptions = {}): Promise<T> {
  return postJson<T>(path, body, options);
}

export function apiPutJson<T>(path: string, body?: unknown, options: ApiRequestOptions = {}): Promise<T> {
  return putJson<T>(path, body, options);
}

export async function putJson<T>(path: string, body?: unknown, options: ApiRequestOptions = {}): Promise<T> {
  const response = await fetch(path, {
    method: "PUT",
    signal: options.signal,
    headers: buildMutationHeaders(),
    body: body !== undefined ? JSON.stringify(body) : undefined
  });

  if (!response.ok) {
    throw await buildApiError(path, response);
  }

  checkEvidenceResponse(path, response, options);
  return readJsonResponse<T>(path, response);
}

export async function patchJson<T>(path: string, body?: unknown, options: ApiRequestOptions = {}): Promise<T> {
  const response = await fetch(path, {
    method: "PATCH",
    signal: options.signal,
    headers: buildMutationHeaders(),
    body: body !== undefined ? JSON.stringify(body) : undefined
  });

  if (!response.ok) {
    throw await buildApiError(path, response);
  }

  return readJsonResponse<T>(path, response);
}

export async function deleteJson<T>(path: string, options: ApiRequestOptions & { keepalive?: boolean } = {}, body?: unknown): Promise<T> {
  const response = await fetch(path, {
    method: "DELETE",
    signal: options.signal,
    ...(options.keepalive ? { keepalive: true } : {}),
    headers: buildMutationHeaders(),
    body: body !== undefined ? JSON.stringify(body) : undefined
  });

  if (!response.ok) {
    throw await buildApiError(path, response);
  }

  return readJsonResponse<T>(path, response);
}

function buildMutationHeaders(): Record<string, string> {
  const headers: Record<string, string> = {
    Accept: "application/json",
    "Content-Type": "application/json"
  };

  const csrfToken = readCookie(csrfCookieName);
  if (csrfToken) {
    headers[csrfHeaderName] = csrfToken;
  }

  return headers;
}

function buildMultipartMutationHeaders(): Record<string, string> {
  const headers: Record<string, string> = {
    Accept: "application/json"
  };

  const csrfToken = readCookie(csrfCookieName);
  if (csrfToken) {
    headers[csrfHeaderName] = csrfToken;
  }

  return headers;
}

function readCookie(name: string): string | undefined {
  if (typeof document === "undefined" || !document.cookie) {
    return undefined;
  }

  const prefix = `${name}=`;
  const cookie = document.cookie
    .split(";")
    .map((part) => part.trim())
    .find((part) => part.startsWith(prefix));
  if (!cookie) {
    return undefined;
  }

  return decodeURIComponent(cookie.slice(prefix.length));
}

async function readJsonResponse<T>(path: string, response: Response, decodeJson?: (body: string) => T): Promise<T> {
  if (response.status === 204 || response.status === 205) {
    return null as T;
  }

  if (decodeJson) {
    try {
      return decodeJson(await response.text());
    } catch (error) {
      throw new ApiResponseFormatError(path, error);
    }
  }

  const textFallback = typeof response.clone === "function" ? response.clone() : response;
  try {
    if (typeof response.json === "function") {
      return await response.json() as T;
    }
  } catch (error) {
    // A cancelled request, or a host that went away part-way through its answer, is not an empty
    // answer: reported as one, it reaches screens as missing data they do not expect.
    if (isAbortError(error) || error instanceof TypeError) {
      throw error;
    }
    const text = await readResponseSuccessBody(textFallback);
    if (!text.trim()) {
      return null as T;
    }

    try {
      return JSON.parse(text) as T;
    } catch {
      // Deliberately reports the enclosing catch's `error` (the response.json() failure),
      // not the fallback JSON.parse failure — the original error is the actionable one.
      throw new ApiResponseFormatError(path, error);
    }
  }

  const text = await readResponseSuccessBody(response);
  if (!text.trim()) {
    return null as T;
  }

  try {
    return JSON.parse(text) as T;
  } catch (error) {
    throw new ApiResponseFormatError(path, error);
  }
}

async function readResponseSuccessBody(response: Response): Promise<string> {
  if (typeof response.text !== "function") {
    return "";
  }

  try {
    return await response.text();
  } catch {
    return "";
  }
}

async function buildApiError(path: string, response: Response) {
  return createApiErrorFromResponseBody(
    path,
    response.status,
    await readResponseErrorBody(response),
    readCorrelationId(response)
  );
}

/** The correlation identifier a response carries for support, when the host or a proxy set one. */
function readCorrelationId(response: Response): string | null {
  // Test doubles and some polyfills hand back a response without a Headers object.
  if (typeof response.headers?.get !== "function") {
    return null;
  }

  return response.headers.get("x-correlation-id") ?? response.headers.get("x-request-id");
}

async function readResponseErrorBody(response: Response): Promise<string> {
  try {
    return await response.text();
  } catch {
    return "";
  }
}

export async function getDevelopmentSearchFallback(query: string, take: number, activeOnly: boolean) {
  if (!import.meta.env.DEV || import.meta.env.VITE_MERIDIAN_DEV_MODE) {
    return undefined;
  }

  const { searchDevSecurityMasterEntries } = await import("@/lib/dev-fixtures");
  return searchDevSecurityMasterEntries(query, take, activeOnly);
}
