import { getJson, postJson, postJsonDocument, type ApiRequestOptions } from "@/lib/api/http-client";
import { queryString } from "@/lib/endpoint-query-string";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export interface DeclarativeConnectorInstance {
  instanceId: string;
  connectorId: string;
  displayName: string;
  connectorVersion: string;
  definitionRevision: string;
  instanceRevision: string;
  environment: string;
  baseHost: string;
  priceBasis: string;
  currency: string;
  markets: string[];
  priority: number;
  authenticationType: string;
  /** Name of the secret the instance reads; never the value. */
  secretReference: string | null;
  /** Where an operator supplies the secret (for example an environment variable store). */
  secretSource: string | null;
  revisionRetained: boolean;
}

export interface DeclarativeConnectorDiagnostic {
  path: string;
  code: string;
  message: string;
}

export interface DeclarativeConnectorFailure {
  instanceId: string;
  definitionPath: string;
  diagnostics: DeclarativeConnectorDiagnostic[];
}

export interface DeclarativeConnectorCatalog {
  instances: DeclarativeConnectorInstance[];
  disabledInstanceIds: string[];
  failures: DeclarativeConnectorFailure[];
  retainedOnlyInstanceIds: string[];
  evidenceRetained: boolean;
}

export const HISTORICAL_PRICE_BASES = ["raw", "splitAdjusted", "dividendAdjusted", "fullyAdjusted"] as const;
export type HistoricalPriceBasisName = typeof HISTORICAL_PRICE_BASES[number];

export const HISTORICAL_DATA_USES = ["research", "backtest", "display", "redistribution", "valuation"] as const;
export type HistoricalDataUseName = typeof HISTORICAL_DATA_USES[number];

export interface DeclarativeSourceResolveQuery {
  symbol: string;
  from?: string;
  to?: string;
  priceBasis?: HistoricalPriceBasisName;
  currency?: string;
  use?: HistoricalDataUseName;
  market?: string;
  pin?: string[];
  completeness?: "allowPartial" | "complete" | "attested";
}

export interface HistoricalSourceFinding {
  code: string;
  detail: string;
  blocking: boolean;
}

export interface DeclarativeInstrumentSegment {
  providerSymbol: string;
  from: string | null;
  to: string | null;
}

export interface DeclarativeInstrumentRange {
  from: string | null;
  to: string | null;
}

export type DeclarativeInstrumentStatus = "mapped" | "partially-mapped" | "unresolved" | "pass-through";

export interface DeclarativeInstrumentResolution {
  canonicalSymbol: string;
  status: DeclarativeInstrumentStatus | string;
  segments: DeclarativeInstrumentSegment[];
  unresolved: DeclarativeInstrumentRange[];
}

export interface HistoricalSourceEvaluation {
  instanceRevision?: string | null;
  sourceId: string;
  kind: "native" | "declarative" | string;
  eligible: boolean;
  rank: number | null;
  instrument: DeclarativeInstrumentResolution | null;
  findings: HistoricalSourceFinding[];
}

/** The requirement as the server evaluated it; enum members may serialize as names or numbers. */
export interface HistoricalSourceRequirementEcho {
  symbol?: string;
  from?: string | null;
  to?: string | null;
  priceBasis?: string | number | null;
  currency?: string | null;
  use?: string | number | null;
  market?: string | null;
  pinnedSources?: string[] | null;
}

export interface HistoricalSourceDecision {
  requirement: HistoricalSourceRequirementEcho;
  status: "resolved" | "unavailable" | string;
  eligibleInOrder: string[];
  evaluations: HistoricalSourceEvaluation[];
}

export interface DeclarativeSourceResolutionResponse {
  decision: HistoricalSourceDecision;
  scope: string;
}

export function buildDeclarativeResolvePath(query: DeclarativeSourceResolveQuery): string {
  return `${UI_API_ROUTES.DeclarativeConnectorResolve}${queryString({
    symbol: query.symbol,
    from: query.from,
    to: query.to,
    priceBasis: query.priceBasis,
    currency: query.currency,
    use: query.use,
    market: query.market,
    completeness: query.completeness,
    pin: query.pin
  })}`;
}

// Authoritative reads: a development fixture must never stand in for which source would serve data.
const authoritative = (options: ApiRequestOptions): ApiRequestOptions => ({ ...options, allowDevelopmentFallback: false });

export const declarativeConnectorsApi = {
  catalog: (options: ApiRequestOptions = {}) =>
    getJson<DeclarativeConnectorCatalog>(UI_API_ROUTES.DeclarativeConnectors, authoritative(options)),
  resolve: (query: DeclarativeSourceResolveQuery, options: ApiRequestOptions = {}) =>
    getJson<DeclarativeSourceResolutionResponse>(buildDeclarativeResolvePath(query), authoritative(options))
};

export type DeclarativeConnectorsApi = typeof declarativeConnectorsApi;

export interface DeclarativeConnectorHealthSignal {
  code: string;
  severity: string;
  detail: string;
  receiptId?: string | null;
}

export interface DeclarativeConnectorHealth {
  evidenceRetained: boolean;
  instances: {
    instanceId: string;
    status: string;
    lastAdmittedUtc: string | null;
    unverifiableEntries: number;
    signals: DeclarativeConnectorHealthSignal[];
  }[];
}

export interface DeclarativeHealthReceipt {
  receiptId: string;
  instanceId: string;
  instanceRevision: string;
  definitionRevision: string;
  requestedSymbol: string;
  outcome: string;
  rowsAdmitted: number;
  receivedAtUtc: string;
}

export async function getDeclarativeConnectorHealth(options: ApiRequestOptions = {}) {
  const result = await getJson<DeclarativeConnectorHealth>(UI_API_ROUTES.DeclarativeConnectorHealth, authoritative(options));
  if (typeof result?.evidenceRetained !== "boolean" || !Array.isArray(result.instances) ||
      result.instances.some(instance => !instance || typeof instance.instanceId !== "string" || !Array.isArray(instance.signals))) {
    throw new Error("Connector health response is unavailable.");
  }
  return result;
}

export async function getDeclarativeHealthReceipt(instanceId: string, receiptId: string, options: ApiRequestOptions = {}) {
  const route = UI_API_ROUTES.DeclarativeConnectorReceipts.replace("{instanceId}", encodeURIComponent(instanceId));
  const result = await getJson<{ receipts: DeclarativeHealthReceipt[] }>(route, authoritative(options));
  return result.receipts.find(receipt => receipt.receiptId === receiptId && receipt.instanceId.toLowerCase() === instanceId.toLowerCase()) ?? null;
}

interface DefinitionCheck {
  valid: boolean;
  diagnostics: DeclarativeConnectorDiagnostic[];
}

interface DefinitionValidation extends DefinitionCheck {
  revision?: string;
  canonicalDefinition?: string;
}

export interface DailyBarPreview extends DefinitionCheck {
  definitionRevision?: string;
  priceBasis: string;
  currency: string;
  outcome: string;
  error?: string;
  rowsReceived: number;
  duplicateRowsCollapsed: number;
  bars?: Array<{ symbol: string; sessionDate: string; open: number; high: number; low: number; close: number; volume: number }>;
  barsOmitted: number;
  rejectionsByCode?: Record<string, number>;
  rejections?: Array<{ rowIndex: number; sessionDate?: string; code: string; detail: string }>;
  unusedSamplePages: number;
}

export interface DailyBarRequest {
  definition: string;
  symbol: string;
  from: string;
  to: string;
  samplePages: string[];
}

export async function previewDailyBars(request: DailyBarRequest, signal: AbortSignal) {
  const bytes = (value: string) => new TextEncoder().encode(value).length;
  if (bytes(request.definition) > 256 * 1024 || bytes(JSON.stringify(request)) > 2 * 1024 * 1024) {
    throw new Error("Limit the definition to 256 KiB and the entire preview request to 2 MiB.");
  }
  // Validate takes a JSON document, while preview takes the same document as a string.
  const options = authoritative({ signal });
  const validation = await postJsonDocument<DefinitionValidation>(UI_API_ROUTES.DeclarativeConnectorValidate, request.definition, options);
  signal.throwIfAborted();
  if (!validation.valid) throw diagnostics(validation);
  const result = await postJson<DailyBarPreview>(UI_API_ROUTES.DeclarativeConnectorPreview, request, options);
  if (!result.valid) throw diagnostics(result);
  if (!validation.revision || validation.revision !== result.definitionRevision || !validation.canonicalDefinition) {
    throw new Error("The preview could not be matched to the validated definition. Run it again.");
  }
  return { result, canonical: validation.canonicalDefinition };
}

function diagnostics(response: DefinitionCheck) {
  return new Error(response.diagnostics.map(d => `${d.path} (${d.code}) — ${d.message}`).join("\n") || "Definition or sample request refused.");
}
