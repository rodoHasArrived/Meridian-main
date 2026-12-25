// Pure presentation model for the declarative source-resolution panel: the connector catalog
// (registered, disabled, rejected and retained-only instances) and the explainable decision of
// which instances may serve a historical daily-bar request. Nothing here performs I/O.
import {
  HISTORICAL_DATA_USES,
  HISTORICAL_PRICE_BASES,
  type DeclarativeConnectorCatalog,
  type DeclarativeInstrumentResolution,
  type DeclarativeSourceResolutionResponse,
  type DeclarativeSourceResolveQuery,
  type HistoricalDataUseName,
  type HistoricalPriceBasisName,
  type HistoricalSourceEvaluation,
  type HistoricalSourceFinding,
  type HistoricalSourceRequirementEcho
} from "@/lib/api/declarative-connectors.api";
import { statedCurrencyCode } from "@/lib/stated-currency";
import type { DesignSystemSeverity } from "@/design-system/status";

/* ------------------------------------------------------------------------------------------ */
/* Labels                                                                                       */
/* ------------------------------------------------------------------------------------------ */

export const PRICE_BASIS_LABELS: Record<HistoricalPriceBasisName, string> = {
  raw: "Raw (unadjusted)",
  splitAdjusted: "Split adjusted",
  dividendAdjusted: "Dividend adjusted",
  fullyAdjusted: "Fully adjusted"
};

export const DATA_USE_LABELS: Record<HistoricalDataUseName, string> = {
  research: "Research",
  backtest: "Backtest",
  display: "Display",
  redistribution: "Redistribution",
  valuation: "Valuation"
};

/** Operator-facing names for the stable finding codes; unknown codes fall back to the code itself. */
export const FINDING_LABELS: Record<string, string> = {
  "source-disabled": "Source disabled",
  "source-inactive": "Source inactive",
  "source-rejected": "Definition rejected",
  "not-pinned": "Not pinned",
  "use-not-entitled": "Use not entitled",
  "entitlement-undeclared": "Entitlement undeclared",
  "price-basis-mismatch": "Price basis mismatch",
  "price-basis-undeclared": "Price basis undeclared",
  "currency-mismatch": "Currency mismatch",
  "currency-undeclared": "Currency undeclared",
  "market-not-covered": "Market not covered",
  "instrument-unresolved": "Instrument unresolved",
  "instrument-partially-mapped": "Instrument partially mapped",
  "instrument-pass-through": "Instrument passed through"
};

const INSTRUMENT_STATUS_LABELS: Record<string, string> = {
  mapped: "Mapped",
  "partially-mapped": "Partially mapped",
  unresolved: "Unresolved",
  "pass-through": "Passed through unchanged"
};

const INSTRUMENT_STATUS_SEVERITY: Record<string, DesignSystemSeverity> = {
  mapped: "ready",
  "partially-mapped": "review",
  unresolved: "blocked",
  "pass-through": "info"
};

export function findingLabel(code: string): string {
  return FINDING_LABELS[code] ?? code;
}

export function priceBasisLabel(value: string | number | null | undefined): string {
  if (value === null || value === undefined || value === "") return "Any declared basis";
  if (typeof value === "string") {
    if (value === "notApplicable") return "Not applicable (no price bars)";
    const known = HISTORICAL_PRICE_BASES.find((basis) => basis.toLowerCase() === value.toLowerCase());
    return known ? PRICE_BASIS_LABELS[known] : value;
  }
  return String(value);
}

function dataUseLabel(value: string | number | null | undefined): string {
  if (value === null || value === undefined || value === "") return DATA_USE_LABELS.research;
  if (typeof value === "number") {
    // The server enum is declared in the same order as HISTORICAL_DATA_USES.
    const byIndex = HISTORICAL_DATA_USES[value];
    return byIndex ? DATA_USE_LABELS[byIndex] : String(value);
  }
  const known = HISTORICAL_DATA_USES.find((use) => use === value.toLowerCase());
  return known ? DATA_USE_LABELS[known] : value;
}

export function formatRange(from: string | null | undefined, to: string | null | undefined): string {
  if (!from && !to) return "All dates";
  return `${from || "open start"} to ${to || "open end"}`;
}

/* ------------------------------------------------------------------------------------------ */
/* Catalog                                                                                      */
/* ------------------------------------------------------------------------------------------ */

export interface DeclarativeCatalogRow {
  rowId: string;
  instanceId: string;
  displayName: string;
  connectorText: string;
  state: "registered" | "disabled";
  stateLabel: string;
  severity: DesignSystemSeverity;
  environment: string;
  baseHost: string;
  priceBasisText: string;
  currency: string;
  marketsText: string;
  priority: number;
  /** Secret *name* and where to supply it; never a secret value. */
  credentialText: string;
  revisionText: string;
}

export interface DeclarativeCatalogDiagnosticRow {
  rowId: string;
  instanceId: string;
  definitionPath: string;
  path: string;
  code: string;
  message: string;
}

export interface DeclarativeCatalogModel {
  rows: DeclarativeCatalogRow[];
  diagnostics: DeclarativeCatalogDiagnosticRow[];
  rejectedInstanceIds: string[];
  /** Disabled instance IDs the catalog does not otherwise describe. */
  disabledOnlyIds: string[];
  retainedOnlyIds: string[];
  counts: { registered: number; disabled: number; rejected: number; retainedOnly: number };
  summaryText: string;
  evidenceText: string;
  isEmpty: boolean;
}

function credentialText(authenticationType: string, secretReference: string | null, secretSource: string | null): string {
  const auth = authenticationType?.trim() || "none";
  if (!secretReference) return auth.toLowerCase() === "none" ? "No credential" : `${auth} · no secret name declared`;
  return `${auth} · secret name ${secretReference}${secretSource ? ` · supply via ${secretSource}` : ""}`;
}

function sameId(left: string, right: string): boolean {
  return left.localeCompare(right, undefined, { sensitivity: "accent" }) === 0;
}

export function buildDeclarativeCatalogModel(catalog: DeclarativeConnectorCatalog): DeclarativeCatalogModel {
  const instances = catalog.instances ?? [];
  const disabledIds = catalog.disabledInstanceIds ?? [];
  const failures = catalog.failures ?? [];
  const retainedOnlyIds = catalog.retainedOnlyInstanceIds ?? [];
  const isDisabled = (id: string) => disabledIds.some((disabled) => sameId(disabled, id));

  const rows: DeclarativeCatalogRow[] = [...instances]
    .sort((left, right) => left.priority - right.priority || left.instanceId.localeCompare(right.instanceId))
    .map((instance) => {
      const disabled = isDisabled(instance.instanceId);
      return {
        rowId: instance.instanceId,
        instanceId: instance.instanceId,
        displayName: instance.displayName || instance.instanceId,
        connectorText: `${instance.connectorId} v${instance.connectorVersion}`,
        state: disabled ? "disabled" : "registered",
        stateLabel: disabled ? "Disabled" : "Registered",
        severity: disabled ? "review" : "ready",
        environment: instance.environment,
        baseHost: instance.baseHost,
        priceBasisText: priceBasisLabel(instance.priceBasis),
        currency: instance.currency || "Undeclared",
        marketsText: instance.markets?.length ? instance.markets.join(", ") : "Undeclared",
        priority: instance.priority,
        credentialText: credentialText(instance.authenticationType, instance.secretReference, instance.secretSource),
        revisionText: `Definition ${instance.definitionRevision} · instance ${instance.instanceRevision}${instance.revisionRetained ? " · retained" : ""}`
      };
    });

  const diagnostics: DeclarativeCatalogDiagnosticRow[] = failures.flatMap((failure, failureIndex) => {
    const entries = failure.diagnostics?.length
      ? failure.diagnostics
      : [{ path: "$", code: "rejected", message: "The definition was rejected without a diagnostic." }];
    return entries.map((diagnostic, index) => ({
      rowId: `${failure.instanceId}:${failureIndex}:${index}`,
      instanceId: failure.instanceId,
      definitionPath: failure.definitionPath,
      path: diagnostic.path,
      code: diagnostic.code,
      message: diagnostic.message
    }));
  });

  const disabledOnlyIds = disabledIds.filter((id) => !instances.some((instance) => sameId(instance.instanceId, id)));
  const registered = rows.filter((row) => row.state === "registered").length;
  const counts = {
    registered,
    disabled: new Set(disabledIds.map((id) => id.toLowerCase())).size,
    rejected: failures.length,
    retainedOnly: retainedOnlyIds.length
  };

  return {
    rows,
    diagnostics,
    rejectedInstanceIds: failures.map((failure) => failure.instanceId),
    disabledOnlyIds,
    retainedOnlyIds,
    counts,
    summaryText: `${counts.registered} registered · ${counts.disabled} disabled · ${counts.rejected} rejected · ${counts.retainedOnly} retained only`,
    evidenceText: catalog.evidenceRetained
      ? "Revision and receipt evidence is retained for these instances."
      : "Revision evidence is not retained on this host; retained-only instances cannot be listed.",
    isEmpty: instances.length === 0 && failures.length === 0 && disabledIds.length === 0 && retainedOnlyIds.length === 0
  };
}

/* ------------------------------------------------------------------------------------------ */
/* Request form                                                                                 */
/* ------------------------------------------------------------------------------------------ */

export interface SourceResolutionFormState {
  symbol: string;
  from: string;
  to: string;
  priceBasis: HistoricalPriceBasisName | "";
  currency: string;
  use: HistoricalDataUseName;
  market: string;
  /** Comma- or whitespace-separated source IDs, in preference order. */
  pinned: string;
  completeness?: DeclarativeSourceResolveQuery["completeness"];
}

export const DEFAULT_SOURCE_RESOLUTION_FORM: SourceResolutionFormState = {
  symbol: "",
  from: "",
  to: "",
  priceBasis: "",
  currency: "",
  use: "research",
  market: "",
  pinned: ""
};

const ISO_DATE = /^\d{4}-\d{2}-\d{2}$/;
const ISO_CURRENCY = /^[A-Za-z]{3}$/;

export function parsePinnedSources(value: string): string[] {
  const seen = new Set<string>();
  const result: string[] = [];
  for (const entry of value.split(/[\s,]+/)) {
    const trimmed = entry.trim();
    if (trimmed && !seen.has(trimmed.toLowerCase())) {
      seen.add(trimmed.toLowerCase());
      result.push(trimmed);
    }
  }
  return result;
}

export type SourceResolutionQueryResult =
  | { kind: "valid"; query: DeclarativeSourceResolveQuery }
  | { kind: "invalid"; errors: string[] };

/** Validates the form the same way the server does, so obvious mistakes never leave the browser. */
export function buildSourceResolutionQuery(form: SourceResolutionFormState): SourceResolutionQueryResult {
  const errors: string[] = [];
  const symbol = form.symbol.trim();
  if (!symbol) errors.push("Enter a symbol.");
  else if (symbol.length > 64) errors.push("Symbol must be at most 64 characters.");
  const from = form.from.trim();
  const to = form.to.trim();
  if (from && !ISO_DATE.test(from)) errors.push("From must be a yyyy-MM-dd date.");
  if (to && !ISO_DATE.test(to)) errors.push("To must be a yyyy-MM-dd date.");
  if (from && to && ISO_DATE.test(from) && ISO_DATE.test(to) && from > to) errors.push("From must not be after To.");
  const currency = form.currency.trim();
  if (currency && !ISO_CURRENCY.test(currency)) errors.push("Currency must be a three-letter ISO 4217 code.");
  if (errors.length > 0) return { kind: "invalid", errors };

  const pin = parsePinnedSources(form.pinned);
  if (form.pinned.trim() && !pin.length) return { kind: "invalid", errors: ["Enter a source name or clear pinned sources."] };
  const market = form.market.trim();
  return {
    kind: "valid",
    query: {
      symbol,
      ...(from ? { from } : {}),
      ...(to ? { to } : {}),
      ...(form.priceBasis ? { priceBasis: form.priceBasis } : {}),
      ...(currency ? { currency: statedCurrencyCode(currency) } : {}),
      use: form.use,
      ...(form.completeness ? { completeness: form.completeness } : {}),
      ...(market ? { market } : {}),
      ...(pin.length > 0 ? { pin } : {})
    }
  };
}

/* ------------------------------------------------------------------------------------------ */
/* Decision                                                                                     */
/* ------------------------------------------------------------------------------------------ */

export interface SourceFindingModel {
  key: string;
  code: string;
  label: string;
  detail: string;
  blocking: boolean;
}

export interface InstrumentResolutionModel {
  canonicalSymbol: string;
  status: string;
  statusLabel: string;
  severity: DesignSystemSeverity;
  segments: { key: string; providerSymbol: string; rangeText: string }[];
  unresolved: { key: string; rangeText: string }[];
}

export interface SourceEvaluationModel {
  sourceId: string;
  kindLabel: string;
  eligible: boolean;
  rank: number | null;
  rankText: string;
  severity: DesignSystemSeverity;
  blocking: SourceFindingModel[];
  notes: SourceFindingModel[];
  instrument: InstrumentResolutionModel | null;
}

export interface SourceResolutionModel {
  status: "resolved" | "unavailable";
  severity: DesignSystemSeverity;
  headline: string;
  detail: string;
  requirementFacts: { label: string; value: string }[];
  eligible: SourceEvaluationModel[];
  excluded: SourceEvaluationModel[];
  scopeText: string;
}

function mapFindings(findings: HistoricalSourceFinding[], sourceId: string, blocking: boolean): SourceFindingModel[] {
  return findings
    .filter((finding) => finding.blocking === blocking)
    .map((finding, index) => ({
      key: `${sourceId}:${blocking ? "b" : "n"}:${index}:${finding.code}`,
      code: finding.code,
      label: findingLabel(finding.code),
      detail: finding.detail,
      blocking: finding.blocking
    }));
}

function mapInstrument(instrument: DeclarativeInstrumentResolution | null, sourceId: string): InstrumentResolutionModel | null {
  if (!instrument) return null;
  return {
    canonicalSymbol: instrument.canonicalSymbol,
    status: instrument.status,
    statusLabel: INSTRUMENT_STATUS_LABELS[instrument.status] ?? instrument.status,
    severity: INSTRUMENT_STATUS_SEVERITY[instrument.status] ?? "action",
    segments: (instrument.segments ?? []).map((segment, index) => ({
      key: `${sourceId}:segment:${index}`,
      providerSymbol: segment.providerSymbol,
      rangeText: formatRange(segment.from, segment.to)
    })),
    unresolved: (instrument.unresolved ?? []).map((range, index) => ({
      key: `${sourceId}:gap:${index}`,
      rangeText: formatRange(range.from, range.to)
    }))
  };
}

function mapEvaluation(evaluation: HistoricalSourceEvaluation, eligible: boolean, rank: number | null): SourceEvaluationModel {
  const findings = evaluation.findings ?? [];
  return {
    sourceId: evaluation.sourceId,
    kindLabel: evaluation.kind === "declarative" ? "Declarative" : evaluation.kind === "native" ? "Native" : evaluation.kind,
    eligible,
    rank,
    rankText: rank !== null ? `#${rank}` : "Excluded",
    severity: eligible ? "ready" : "blocked",
    blocking: mapFindings(findings, evaluation.sourceId, true),
    notes: mapFindings(findings, evaluation.sourceId, false),
    instrument: mapInstrument(evaluation.instrument, evaluation.sourceId)
  };
}

function requirementFacts(requirement: HistoricalSourceRequirementEcho | undefined, query: DeclarativeSourceResolveQuery | null) {
  const symbol = requirement?.symbol ?? query?.symbol ?? "";
  const pinned = requirement?.pinnedSources ?? query?.pin ?? [];
  return [
    { label: "Symbol", value: symbol || "Not stated" },
    { label: "Sessions", value: formatRange(requirement?.from ?? query?.from, requirement?.to ?? query?.to) },
    { label: "Price basis", value: priceBasisLabel(requirement?.priceBasis ?? query?.priceBasis) },
    { label: "Currency", value: requirement?.currency ?? query?.currency ?? "Any declared currency" },
    { label: "Use", value: dataUseLabel(requirement?.use ?? query?.use) },
    { label: "Market", value: requirement?.market ?? query?.market ?? "Any market" },
    { label: "Pinned sources", value: pinned.length > 0 ? pinned.join(" → ") : "None (all sources considered)" }
  ];
}

/**
 * Orders eligible sources exactly as the server will try them (`eligibleInOrder`), and keeps every
 * excluded source with its blocking findings. A decision with no eligible source is always the
 * explicit `unavailable` state, never an empty success.
 */
export function buildSourceResolutionModel(
  response: DeclarativeSourceResolutionResponse,
  query: DeclarativeSourceResolveQuery | null = null
): SourceResolutionModel {
  const decision = response.decision;
  const evaluations = decision.evaluations ?? [];
  const order = decision.eligibleInOrder ?? [];
  const byId = new Map(evaluations.map((evaluation) => [evaluation.sourceId.toLowerCase(), evaluation]));

  const eligible: SourceEvaluationModel[] = [];
  const placed = new Set<string>();
  order.forEach((sourceId, index) => {
    const key = sourceId.toLowerCase();
    if (placed.has(key)) return;
    placed.add(key);
    const evaluation = byId.get(key) ?? { sourceId, kind: "declarative", eligible: true, rank: index + 1, instrument: null, findings: [] };
    eligible.push(mapEvaluation(evaluation, true, index + 1));
  });
  // Defensive: an evaluation marked eligible but missing from the order still shows, after the ordered ones.
  evaluations
    .filter((evaluation) => evaluation.eligible && !placed.has(evaluation.sourceId.toLowerCase()))
    .sort((left, right) => (left.rank ?? Number.MAX_SAFE_INTEGER) - (right.rank ?? Number.MAX_SAFE_INTEGER))
    .forEach((evaluation) => {
      placed.add(evaluation.sourceId.toLowerCase());
      eligible.push(mapEvaluation(evaluation, true, eligible.length + 1));
    });

  const excluded = evaluations
    .filter((evaluation) => !placed.has(evaluation.sourceId.toLowerCase()))
    .map((evaluation) => mapEvaluation(evaluation, false, null));

  const resolved = decision.status === "resolved" && eligible.length > 0;
  const symbol = decision.requirement?.symbol ?? query?.symbol ?? "this request";
  const headline = resolved
    ? `${eligible.length} ${eligible.length === 1 ? "source" : "sources"} may serve ${symbol}`
    : `Unavailable: no declarative source may serve ${symbol}`;
  const detail = resolved
    ? `Sources are tried in rank order. ${excluded.length} ${excluded.length === 1 ? "source is" : "sources are"} excluded by a mandatory constraint.`
    : evaluations.length === 0
      ? "No declarative connector instance is configured, so nothing was evaluated. A backfill with this requirement would fail rather than fall back to another source."
      : "Every configured source fails at least one mandatory constraint. A backfill with this requirement would fail rather than fall back to another source.";

  return {
    status: resolved ? "resolved" : "unavailable",
    severity: resolved ? "ready" : "blocked",
    headline,
    detail,
    requirementFacts: requirementFacts(decision.requirement, query),
    eligible,
    excluded,
    scopeText: response.scope === "declarative-instances"
      ? "Scope: declarative connector instances only. Native providers are routed separately."
      : `Scope: ${response.scope}`
  };
}
