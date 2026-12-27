import { WORKSTATION_ROUTE_CATALOG, workspaceForPath, type WorkstationRoutePath } from "@/lib/workspace";
import type { PortfolioWorkspaceResponse, StrategyWorkspaceResponse, TradingWorkspaceResponse } from "@/types";
import { hasOperatingScopeWindow } from "@/lib/operating-scope/persistence";
import { LocalDate } from "@/lib/local-date";
import { matchesReadAccount, normalizeFundAccountGuid } from "@/lib/fund-account-scope";
import { splitContinuityRoute } from "@/app-shell.workflow-continuity";

export interface AppShellOperatingScopeInput {
  /** Legal entity (fund-structure entity id). Carried on every route; applied where a screen reads it. */
  entityId?: string | null;
  /**
   * Fund (fund-structure fund id). Carried on every route; applied on the routes in
   * {@link FUND_SCOPE_NARROWED_ROUTES} when the organization graph is loaded.
   */
  fundId?: string | null;
  symbol?: string | null;
  fundAccountId?: string | null;
  runId?: string | null;
  provider?: string | null;
  from?: string | null;
  to?: string | null;
  date?: string | null;
  asOf?: string | null;
}

export interface AppShellOperatingScopeItem {
  id: string;
  label: string;
  value: string;
  ariaLabel: string;
}

export interface AppShellOperatingScopeQueryParam {
  key: string;
  value: string;
  scopeKey: AppShellOperatingScopeQueryKey;
}

export type AppShellOperatingScopeQueryKey =
  | "entityId"
  | "fundId"
  | "symbol"
  | "fundAccountId"
  | "runId"
  | "provider"
  | "window";

/**
 * What an unset scope dimension means: nothing is narrowed, so the view covers everything the
 * operator is authorized to see. The empty value never reads "None" or claims nothing is selected,
 * because an unscoped view is not an empty one.
 */
export const OPERATING_SCOPE_ALL_AUTHORIZED = "All authorized";

/** The whole operating scope with no dimension set; the same words Today prints. */
export const OPERATING_SCOPE_EMPTY_SUMMARY = "All authorized scopes";

/**
 * What an unset period means: the window is not narrowed, so each screen shows its own default
 * range. It reads "All periods" rather than "All authorized", because a date window is not an
 * authorization boundary.
 */
export const OPERATING_SCOPE_ALL_PERIODS = "All periods";

/**
 * Display names for identifier dimensions, keyed by dimension (`entityId`, `fundId`,
 * `fundAccountId`). The scope carries ids; a name is shown only when a loaded read model supplied it.
 */
export type OperatingScopeValueLabels = Partial<Record<AppShellOperatingScopeQueryKey, string | null | undefined>>;

/** One labelled dimension of the top-bar scope bar (`Entity › Fund › Account › … › Period`). */
export interface OperatingScopeBarSegment {
  id: AppShellOperatingScopeQueryKey;
  label: string;
  /**
   * The value (a display name when one is known), or {@link OPERATING_SCOPE_ALL_AUTHORIZED} /
   * {@link OPERATING_SCOPE_ALL_PERIODS} when the dimension is not set.
   */
  value: string;
  isSet: boolean;
  /** False when the dimension is set but the current screen does not filter by it. */
  applied: boolean;
}

export interface AppShellOperatingScopeState {
  /** Omitted dimensions stay empty when following links from a shared view. */
  completeScope?: boolean;
  label: string;
  summary: string;
  /** Optional so hand-built scope states predating the entity and fund dimensions stay valid. */
  entityId?: string | null;
  fundId?: string | null;
  subjectSymbol: string | null;
  fundAccountId: string | null;
  runId: string | null;
  provider: string | null;
  hasScope: boolean;
  clearAriaLabel: string | null;
  items: AppShellOperatingScopeItem[];
  queryParams: AppShellOperatingScopeQueryParam[];
}

function readSearchValue(search: string, key: string): string | null {
  if (!search) {
    return null;
  }

  try {
    return new URLSearchParams(search).get(key);
  } catch {
    return null;
  }
}

function normalizeSubjectSymbol(value: string | null): string | null {
  const normalized = value?.trim().toUpperCase().replace(/[^A-Z0-9._-]/g, "") ?? "";
  return normalized.length > 0 ? normalized.slice(0, 16) : null;
}

// On these pages accountId is a fund-account alias. Elsewhere it may be a local ledger
// account identifier and must not be promoted to an operating scope or erased on clear.
function hasFundAccountAlias(route: string | null): boolean {
  const pathname = route ? splitContinuityRoute(route).pathname.replace(/\/+$/, "") : "";
  return pathname === "/portfolio" || pathname === "/accounting/reconciliation/match"
    || pathname === "/trading" || pathname.startsWith("/trading/");
}

// Never strip punctuation or truncate into a different account (including the special "all"
// selector). Invalid links must reach the guarded read as invalid, even over a stored account.
function accountToken(value: string | null | undefined): string | null {
  if (value == null) return null;
  const id = value.trim();
  return /^[A-Za-z0-9._:-]{1,72}$/.test(id) ? id : "invalid-account";
}

function readAccountSelector(search: string, route: string | null): string | null {
  const params = new URLSearchParams(search);
  const ids = params.getAll("fundAccountId");
  const aliases = hasFundAccountAlias(route) ? params.getAll("accountId") : [];
  if (ids.length > 1 || aliases.length > 1 || (ids.length && aliases.length
    && ids[0].trim().toLowerCase() !== aliases[0].trim().toLowerCase())) return "invalid-account";
  return accountToken(ids[0] ?? aliases[0]);
}

export function readOperatingScopeFromSearch(search: string, route: string | null = null): AppShellOperatingScopeInput {
  return {
    entityId: normalizeScopeToken(readSearchValue(search, "entityId"), 72),
    fundId: normalizeScopeToken(readSearchValue(search, "fundId"), 72),
    symbol: normalizeSubjectSymbol(readSearchValue(search, "symbol")),
    fundAccountId: readAccountSelector(search, route),
    runId: normalizeScopeToken(readSearchValue(search, "runId"), 72),
    provider: normalizeScopeLabel(readSearchValue(search, "provider"), 40),
    from: normalizeDateScopeValue(readSearchValue(search, "from")),
    to: normalizeDateScopeValue(readSearchValue(search, "to")),
    date: normalizeDateScopeValue(readSearchValue(search, "date")),
    asOf: normalizeDateScopeValue(readSearchValue(search, "asOf"))
  };
}

export function buildOperatingScopeFromSearch(
  search: string,
  fallback: AppShellOperatingScopeInput | null = null,
  activeRoute: string | null = null
): AppShellOperatingScopeState {
  const routeScope = readOperatingScopeFromSearch(search, activeRoute);
  const completeScope = readSearchValue(search, "scopeMode") === "complete";
  if (completeScope) fallback = null;
  const entityId = routeScope.entityId ?? normalizeScopeToken(fallback?.entityId, 72);
  const fundId = routeScope.fundId ?? normalizeScopeToken(fallback?.fundId, 72);
  const subjectSymbol = routeScope.symbol ?? normalizeSubjectSymbol(fallback?.symbol ?? null);
  const fundAccountId = routeScope.fundAccountId ?? accountToken(fallback?.fundAccountId);
  const runId = routeScope.runId ?? normalizeScopeToken(fallback?.runId, 72);
  const provider = routeScope.provider ?? normalizeScopeLabel(fallback?.provider, 40);
  const period = hasOperatingScopeWindow(routeScope) ? routeScope : fallback;
  const from = normalizeDateScopeValue(period?.from);
  const to = normalizeDateScopeValue(period?.to);
  const date = normalizeDateScopeValue(period?.date);
  const asOf = normalizeDateScopeValue(period?.asOf);
  const windowValue = formatOperatingScopeWindow({ from, to, date, asOf });

  const items: AppShellOperatingScopeItem[] = [
    entityId ? buildOperatingScopeItem("entityId", "Entity", entityId) : null,
    fundId ? buildOperatingScopeItem("fundId", "Fund", fundId) : null,
    subjectSymbol ? buildOperatingScopeItem("symbol", "Subject", subjectSymbol) : null,
    fundAccountId ? buildOperatingScopeItem("fundAccountId", "Account", fundAccountId) : null,
    runId ? buildOperatingScopeItem("runId", "Run", operatingRunScopeLabel(activeRoute)) : null,
    provider ? buildOperatingScopeItem("provider", "Provider", provider) : null,
    windowValue ? buildOperatingScopeItem("window", "Window", windowValue) : null
  ].filter((item): item is AppShellOperatingScopeItem => Boolean(item));

  const queryParams: AppShellOperatingScopeQueryParam[] = [
    entityId ? { key: "entityId", value: entityId, scopeKey: "entityId" as const } : null,
    fundId ? { key: "fundId", value: fundId, scopeKey: "fundId" as const } : null,
    subjectSymbol ? { key: "symbol", value: subjectSymbol, scopeKey: "symbol" as const } : null,
    fundAccountId ? { key: "fundAccountId", value: fundAccountId, scopeKey: "fundAccountId" as const } : null,
    runId ? { key: "runId", value: runId, scopeKey: "runId" as const } : null,
    provider ? { key: "provider", value: provider, scopeKey: "provider" as const } : null,
    from ? { key: "from", value: from, scopeKey: "window" as const } : null,
    to ? { key: "to", value: to, scopeKey: "window" as const } : null,
    date ? { key: "date", value: date, scopeKey: "window" as const } : null,
    asOf ? { key: "asOf", value: asOf, scopeKey: "window" as const } : null
  ].filter((item): item is AppShellOperatingScopeQueryParam => Boolean(item));

  const summary = items.length > 0
    ? items.map((item) => `${item.label}: ${item.value}`).join(" / ")
    : OPERATING_SCOPE_EMPTY_SUMMARY;

  return {
    label: "Operating scope",
    ...(completeScope ? { completeScope: true } : {}),
    summary,
    entityId,
    fundId,
    subjectSymbol,
    fundAccountId,
    runId,
    provider,
    hasScope: items.length > 0,
    clearAriaLabel: buildOperatingScopeClearAriaLabel(items, subjectSymbol),
    items,
    queryParams
  };
}

function operatingRunScopeLabel(route: string | null): string {
  if (!route) {
    return "Selected run";
  }

  const workspaceKey = workspaceForPath(splitContinuityRoute(route).pathname).key;
  switch (workspaceKey) {
    case "accounting":
      return "Selected ledger run";
    case "reporting":
      return "Selected report run";
    default:
      return "Selected run";
  }
}

export function readOperatingContextSymbolFromSearch(search: string): string | null {
  return readOperatingScopeFromSearch(search).symbol ?? null;
}

export function normalizeOperatingContextSymbol(value: string | null | undefined): string | null {
  return normalizeSubjectSymbol(value ?? null);
}

const periodFields = ["from", "to", "date", "asOf"] as const;
const hasPeriodSelector = (params: URLSearchParams) => periodFields.some((key) => params.has(key));

/** Copy context even where the route retains it. Explicit record links own their scope. */
export function carryScopeToSharedView(url: URL, scope: AppShellOperatingScopeInput): void {
  if (hasExplicitRecordScope(url.searchParams)) return;
  url.searchParams.set("scopeMode", "complete");
  const hasWindow = hasPeriodSelector(url.searchParams);
  const hasAccount = hasFundAccountAlias(url.pathname.replace(/^\/workstation\//, "/")) && url.searchParams.has("accountId");
  for (const key of operatingScopeQueryParamKeys) {
    if (hasWindow && periodFields.some((field) => field === key)) continue;
    if (key === "fundAccountId" && hasAccount) continue;
    const value = scope[key];
    if (value && !url.searchParams.has(key)) url.searchParams.set(key, value);
  }
}

/** The page's search string with its whole scope, so it reopens in that scope even when none was selected. */
export function completeScopeSearch(pathname: string, search: string, scope: AppShellOperatingScopeInput): string {
  const url = new URL("https://workstation.invalid");
  url.pathname = pathname;
  url.search = search;
  carryScopeToSharedView(url, scope);
  return url.search;
}

export function appendOperatingScopeToRoute(route: string, operatingScope: AppShellOperatingScopeState): string {
  // Even an empty selection must stay isolated on the next page or in a new tab.
  if (operatingScope.completeScope) {
    const destination = new URLSearchParams(route.split("#")[0].split("?")[1] ?? "");
    if (hasExplicitRecordScope(destination)) return route;
    route = appendSearchValue(route, "scopeMode", "complete", true);
  }
  if (!operatingScope.hasScope) return route;
  const carriedScopeKeys = operatingScopeCarriedKeysForRoute(route);
  return operatingScope.queryParams
    .filter((item) => carriedScopeKeys.has(item.scopeKey))
    .reduce((current, item) => appendSearchValue(current, item.key, item.value, true), route);
}

/**
 * Scope dimensions the shell writes into any in-app URL that lacks them (Phase 1, P2 step 1).
 * Only the fund hierarchy travels this way: these are what URL-reading screens filter by, and
 * losing them after a plain catalog link silently widened the data while the scope bar still
 * showed the stored scope. Symbol, run, provider and date windows keep travelling only through
 * the view-model link builders that already add them.
 */
const CENTRALLY_CARRIED_SCOPE_PARAMS: ReadonlySet<string> = new Set(["entityId", "fundId", "fundAccountId"]);

/** Record links carry their own authorized view scope. Remembered filters stay available elsewhere. */
export function hasExplicitRecordScope(search: string | URLSearchParams): boolean {
  const params = typeof search === "string" ? new URLSearchParams(search) : search;
  return params.get("recordScope") === "1";
}

/**
 * Returns `search` with the stored scope's fund hierarchy added for the keys the route's workspace
 * carries. Values already on the URL win, and `accountId` counts as an explicit fund account.
 * Returns the original string when nothing needs adding, so callers can compare by identity.
 */
export function carryOperatingScopeIntoSearch(pathname: string, search: string, scope: AppShellOperatingScopeInput | null | undefined): string {
  if (!scope || hasExplicitRecordScope(search)) return search;
  const state = buildOperatingScopeFromSearch("", scope);
  if (!state.hasScope) return search;
  const carried = operatingScopeCarriedKeysForRoute(pathname);
  const params = new URLSearchParams(search);
  let changed = false;
  for (const item of state.queryParams) {
    if (!CENTRALLY_CARRIED_SCOPE_PARAMS.has(item.key) || !carried.has(item.scopeKey) || params.has(item.key)) continue;
    if (item.key === "fundAccountId" && hasFundAccountAlias(pathname) && params.has("accountId")) continue;
    params.set(item.key, item.value);
    changed = true;
  }
  if (!changed) return search;
  const next = params.toString();
  return next ? `?${next}` : "";
}

/**
 * Routes whose screen narrows its fund-account rows to the chosen entity and fund client-side,
 * using the organization graph (`lib/operating-scope/fund-scope-narrowing.ts`): the Portfolio
 * brokerage household (accounts and positions), the Accounting close calendar (close workflows),
 * the Close hub workflow list, Reconciliation breaks and the statement fetch schedules on Statement import.
 * A route matches itself and its sub-paths. The Close hub also applies `entityId` to its
 * close-readiness read (`ACCOUNTING_ENTITY_ROUTES`); the two add the same key and coexist.
 */
export const FUND_SCOPE_NARROWED_ROUTES: readonly string[] = [
  WORKSTATION_ROUTE_CATALOG.portfolioBrokerageSync,
  WORKSTATION_ROUTE_CATALOG.accountingCloseCalendar,
  WORKSTATION_ROUTE_CATALOG.accountingReconciliationMatch,
  WORKSTATION_ROUTE_CATALOG.accountingClose,
  WORKSTATION_ROUTE_CATALOG.accountingStatementImport
];

/**
 * What the route resolver needs beyond the route. `fundStructureReady` is true when the
 * organization graph is loaded: only then can a fund-narrowing screen place accounts under a fund
 * or entity, so only then are Entity and Fund applied there. Without it they stay "retained".
 */
export interface OperatingScopeRouteOptions {
  ledgerRead?: { runId: string; asOf: string } | null;
  fundStructureReady?: boolean;
  search?: string;
  scope?: AppShellOperatingScopeInput;
  trading?: TradingWorkspaceResponse | null;
  portfolio?: PortfolioWorkspaceResponse | null;
  strategy?: StrategyWorkspaceResponse | null;
}

/** Whether the route's screen narrows rows by entity and fund (when the graph is loaded). */
export function routeNarrowsByFundScope(route: string): boolean {
  const pathname = splitContinuityRoute(route).pathname.replace(/\/+$/, "") || "/";
  return FUND_SCOPE_NARROWED_ROUTES.some((candidate) => pathname === candidate || pathname.startsWith(`${candidate}/`));
}

/**
 * The scope dimensions that actually filter data on the given route's workspace.
 * A set dimension not in this list is carried (sticky) but not applied here — the
 * basis for the "not filtered on this workspace" hint in the scope display.
 */
export function operatingScopeDimensionsForRoute(
  route: string,
  options: OperatingScopeRouteOptions = {}
): AppShellOperatingScopeQueryKey[] {
  return [...operatingScopeKeysForRoute(route, options)];
}

/** Navigation describes what travels to the destination. No read has occurred there yet. */
export function summarizeOperatingScopeForRoute(
  route: string,
  operatingScope: AppShellOperatingScopeState
): string | null {
  if (!operatingScope.hasScope) {
    return null;
  }

  const allowedScopeKeys = operatingScopeCarriedKeysForRoute(route);
  const items = operatingScope.items.filter((item) => allowedScopeKeys.has(scopeKeyForOperatingScopeItem(item)));
  return items.length > 0
    ? items.map((item) => `${item.label}: ${item.value}`).join(" / ")
    : null;
}

/**
 * The scope bar's labelled dimensions, in the order the bar prints them:
 * `Entity › Fund › Account › [Subject › Run › Provider ›] Period`. Entity, Fund, Account and Period
 * are always returned; an unset Entity, Fund or Account reads "All authorized" and an unset Period
 * reads "All periods" (the bar itself prints only the set ones). Subject, Run and Provider are
 * returned only when set. `dimensionsInEffect` marks
 * set dimensions the current screen does not filter by; `valueLabels` replaces an id with the
 * display name a loaded read model supplied for it.
 */
export function buildOperatingScopeBarSegments(
  operatingScope: AppShellOperatingScopeState,
  dimensionsInEffect?: readonly AppShellOperatingScopeQueryKey[],
  valueLabels?: OperatingScopeValueLabels
): OperatingScopeBarSegment[] {
  const valueFor = (key: AppShellOperatingScopeQueryKey) =>
    operatingScope.items.find((item) => scopeKeyForOperatingScopeItem(item) === key)?.value ?? null;
  const segment = (id: AppShellOperatingScopeQueryKey, label: string): OperatingScopeBarSegment => {
    const value = valueFor(id);
    const named = value !== null ? valueLabels?.[id]?.trim() : null;
    return {
      id,
      label,
      value: value === null
        ? id === "window" ? OPERATING_SCOPE_ALL_PERIODS : OPERATING_SCOPE_ALL_AUTHORIZED
        : named || value,
      isSet: value !== null,
      applied: value === null || !dimensionsInEffect || dimensionsInEffect.includes(id)
    };
  };

  return [
    segment("entityId", "Entity"),
    segment("fundId", "Fund"),
    segment("fundAccountId", "Account"),
    segment("symbol", "Subject"),
    segment("runId", "Run"),
    segment("provider", "Provider"),
    segment("window", "Period")
  ].filter((item) => item.isSet || ALWAYS_SHOWN_BAR_DIMENSIONS.has(item.id));
}

const ALWAYS_SHOWN_BAR_DIMENSIONS: ReadonlySet<AppShellOperatingScopeQueryKey> = new Set([
  "entityId",
  "fundId",
  "fundAccountId",
  "window"
]);

/**
 * The scope a screen's figures are counted over, as one short label: the dimensions the route
 * applies ("Account fund-1 · Subject MSFT"), or {@link OPERATING_SCOPE_EMPTY_SUMMARY} when none
 * is set or none applies on this route.
 */
export function describeOperatingScopeForRoute(
  route: string,
  operatingScope: AppShellOperatingScopeState,
  options: OperatingScopeRouteOptions = {}
): string {
  if (!operatingScope.hasScope) {
    return OPERATING_SCOPE_EMPTY_SUMMARY;
  }

  const applicability = operatingScopeApplicabilityForRoute(route, options);
  if (operatingScope.fundAccountId && applicability.fundAccountId.status === "unavailable") {
    return "Account scope unavailable";
  }
  if (operatingScope.runId && applicability.runId.status === "unavailable") return "Run scope unavailable";
  const items = operatingScope.items.filter((item) => applicability[scopeKeyForOperatingScopeItem(item)].status === "applied");
  return items.length > 0
    ? items.map((item) => `${item.label} ${item.value}`).join(" · ")
    : OPERATING_SCOPE_EMPTY_SUMMARY;
}

export function removeOperatingScopeFromSearch(search: string, route: string | null = null): string {
  const params = new URLSearchParams(search);
  params.delete("scopeMode");
  if (hasFundAccountAlias(route)) params.delete("accountId");
  operatingScopeQueryParamKeys.forEach((key) => params.delete(key));
  const next = params.toString();
  return next ? `?${next}` : "";
}

function buildOperatingScopeItem(id: string, label: string, value: string): AppShellOperatingScopeItem {
  return {
    id,
    label,
    value,
    ariaLabel: `${label}: ${value}`
  };
}

function buildOperatingScopeClearAriaLabel(
  items: AppShellOperatingScopeItem[],
  subjectSymbol: string | null
): string | null {
  if (items.length === 0) {
    return null;
  }

  if (items.length === 1 && subjectSymbol) {
    return `Clear ${subjectSymbol} operating context`;
  }

  return `Clear operating scope: ${items.map((item) => `${item.label} ${item.value}`).join(", ")}`;
}

function scopeKeyForOperatingScopeItem(item: AppShellOperatingScopeItem): AppShellOperatingScopeQueryKey {
  switch (item.id) {
    case "entityId":
      return "entityId";
    case "fundId":
      return "fundId";
    case "symbol":
    case "subject":
      return "symbol";
    case "fundAccountId":
      return "fundAccountId";
    case "runId":
      return "runId";
    case "provider":
      return "provider";
    case "window":
    default:
      return "window";
  }
}

function normalizeScopeToken(value: string | null | undefined, maxLength: number): string | null {
  const normalized = value?.trim().replace(/[^A-Za-z0-9._:-]/g, "") ?? "";
  return normalized.length > 0 ? normalized.slice(0, maxLength) : null;
}

function normalizeScopeLabel(value: string | null | undefined, maxLength: number): string | null {
  const normalized = value?.trim().replace(/[^A-Za-z0-9 ._-]/g, "").replace(/\s+/g, " ") ?? "";
  return normalized.length > 0 ? normalized.slice(0, maxLength) : null;
}

function normalizeDateScopeValue(value: string | null | undefined): string | null {
  const normalized = value?.trim().replace(/[^0-9A-Za-z:._+-]/g, "") ?? "";
  return normalized.length > 0 ? normalized.slice(0, 32) : null;
}

function formatOperatingScopeWindow({
  from,
  to,
  date,
  asOf
}: Pick<AppShellOperatingScopeInput, "from" | "to" | "date" | "asOf">): string | null {
  if (from && to && from === to) {
    return from;
  }

  if (from || to) {
    return `${from ?? "Start"} to ${to ?? "Now"}`;
  }

  if (date) {
    return date;
  }

  return asOf ? `as of ${asOf}` : null;
}

export type ScopeApplicability = "applied" | "retained" | "required" | "unavailable";

export type OperatingScopeApplicability = Record<AppShellOperatingScopeQueryKey, {
  status: ScopeApplicability;
  dataset?: string;
}>;

type DatasetScope = {
  label: string;
  /** Parameters the screen uses directly to constrain this particular dataset. */
  query?: readonly ("entityId" | "fundAccountId" | "symbol")[];
  accountEvidence?: "orders" | "positions" | "trading" | "portfolio";
};

// A parameter on a link is not evidence of filtering. Ledger Explorer uses its own ledgerBookId
// and periodId. Report generation resolves its own parameters. Provider, backfill and assurance
// lists use local selections. None of these inherits a global filter by virtue of URL transport.
// No declaration here grants permission or selects the target of a command.
const DATASET_SCOPE: Readonly<Partial<Record<WorkstationRoutePath, DatasetScope>>> = {
  "/trading": { label: "Orders and positions", accountEvidence: "trading" },
  "/trading/orders": { label: "Orders", accountEvidence: "orders" },
  "/trading/positions": { label: "Positions", accountEvidence: "positions" },
  "/portfolio": { label: "Live holdings", accountEvidence: "portfolio" },
  "/portfolio/cash-ladder": { label: "Cash ladder", query: ["fundAccountId"] },
  "/portfolio/brokerage-sync": { label: "Household rows" },
  "/accounting": { label: "Close workflows", query: ["entityId", "fundAccountId"] },
  "/accounting/close": { label: "Close workflows", query: ["entityId", "fundAccountId"] },
  "/accounting/close-calendar": { label: "Close calendar", query: ["fundAccountId"] },
  "/accounting/configure": { label: "Intercompany agreements", query: ["entityId"] },
  "/accounting/journal-entries": { label: "Recurring journals", query: ["entityId"] },
  "/accounting/approvals": { label: "Payment approvals", query: ["entityId"] },
  "/accounting/statement-import": { label: "Statement fetch schedules" },
  "/accounting/reconciliation/match": { label: "Reconciliation breaks", query: ["fundAccountId"] },
  "/data/quotes": { label: "Quote detail", query: ["symbol"] }
};

export function operatingScopeApplicabilityForRoute(
  route: string,
  options: OperatingScopeRouteOptions = {}
): OperatingScopeApplicability {
  const pathname = splitContinuityRoute(route).pathname.replace(/\/+$/, "") || "/";
  const search = options.search ?? route.split("#")[0].split("?")[1] ?? "";
  const params = new URLSearchParams(search);
  const requested = readOperatingScopeFromSearch(search, pathname);
  const scope = options.scope ?? requested;
  const status: OperatingScopeApplicability = {
    entityId: { status: "retained" },
    fundId: { status: "retained" },
    fundAccountId: { status: "retained" },
    symbol: { status: "retained" },
    runId: { status: "retained" },
    provider: { status: "retained" },
    window: { status: "retained" }
  };
  const dataset = DATASET_SCOPE[pathname as WorkstationRoutePath];
  if (dataset) {
    const applied = { status: "applied" as const, dataset: dataset.label };
    for (const key of dataset.query ?? []) {
      // A stored value can still be absent from the screen's query. Quote detail is not
      // the watchlist, the options screener, or the alerts list on the same route.
      if (key === "symbol" && (["watchlist", "alerts", "options"].includes(params.get("view") ?? "")
          || (params.has(key) && params.get(key)?.trim().toUpperCase() !== scope.symbol))) continue;
      if (options.scope && (!requested[key] || requested[key] !== scope[key])) continue;
      if (key === "entityId" && params.has(key) && params.get(key)?.trim() !== scope.entityId) continue;
      status[key] = applied;
    }
    if (options.fundStructureReady && routeNarrowsByFundScope(pathname)) {
      status.entityId = applied;
      status.fundId = applied;
    }
    const evidence = dataset.accountEvidence;
    const account = scope.fundAccountId?.trim().toLowerCase();
    if (account === "all") status.fundAccountId = { status: "retained" };
    if (account && account !== "all" && (evidence || dataset.query?.includes("fundAccountId"))) {
      const valid = normalizeFundAccountGuid(account) && account !== "00000000-0000-0000-0000-000000000000";
      const { trading, portfolio } = options;
      const matches = evidence === "portfolio"
        ? matchesReadAccount(portfolio?.fundAccountId, account) && Array.isArray(portfolio?.positions)
        : matchesReadAccount(trading?.fundAccountId, account)
          && (evidence === "positions" || (trading?.ordersAvailable === true && Array.isArray(trading.openOrders)))
          && (evidence === "orders" || (trading?.positionsAvailable === true && Array.isArray(trading.positions)));
      if (!valid || (evidence && (!matches || (requested.fundAccountId && requested.fundAccountId.toLowerCase() !== account)))) {
        status.fundAccountId = { status: "unavailable", dataset: dataset.label };
      } else if (evidence) {
        status.fundAccountId = applied;
      }
    }
  }

  if (pathname === WORKSTATION_ROUTE_CATALOG.strategyRunLedger) {
    const dataset = "Run ledger";
    if (!requested.runId) {
      if (!scope.runId) status.runId = { status: "required", dataset };
    } else if (requested.runId === scope.runId && params.get("runId")?.trim() === requested.runId
        && options.ledgerRead?.runId === requested.runId
        && options.ledgerRead.asOf === (params.get("asOf") ?? "")) {
      status.runId = { status: "applied", dataset };
      if (LocalDate.fromISO(requested.asOf) && params.get("asOf") === scope.asOf
          && !scope.from && !scope.to && !scope.date) {
        status.window = { status: "applied", dataset };
      }
    } else {
      status.runId = { status: "unavailable", dataset };
    }
  }
  // The promotions route opens a matching run for inspection. It never filters run history.
  if (pathname === WORKSTATION_ROUTE_CATALOG.strategyPromotions && requested.runId
      && !options.strategy?.runs.some((run) => run.id === requested.runId)) {
    status.runId = { status: "unavailable", dataset: "Run detail" };
  }
  return status;
}

const SCOPE_DIMENSION_LABELS: Record<AppShellOperatingScopeQueryKey, string> = {
  entityId: "Entity",
  fundId: "Fund",
  fundAccountId: "Account",
  symbol: "Subject",
  runId: "Run",
  provider: "Provider",
  window: "Period"
};

/** A scope problem the bar states in words, outside the picker: a missing or unusable dimension. */
export interface OperatingScopeAttentionItem {
  id: AppShellOperatingScopeQueryKey;
  kind: "required" | "unavailable";
  /** Visible text, e.g. `Run required for Run ledger` or `Selected account unavailable`. */
  label: string;
  /** The fix, e.g. `Choose run`, `Select account` or `Review scope`. */
  actionLabel: string;
  detail: string;
  /**
   * The on-screen control where the fix is made, when the scope picker cannot make it. A run is
   * chosen in the Run ledger's own run selector; the picker only retains or clears a run.
   */
  focusTargetId?: string;
}

/** The Run ledger screen's in-screen run selector, the one place a run is chosen. */
export const STRATEGY_RUN_LEDGER_RUN_SELECT_ID = "strategy-run-ledger-run-select";

/**
 * The required and unavailable scope states for the current screen, in bar order. A required
 * dimension is unset by definition, so the bar's segments never show it; an unavailable one is
 * set but cannot be read here. `accountRequiredTo` names what a workspace needs one account for
 * ("trade"), for workspaces that require an account without route applicability saying so.
 */
export function buildOperatingScopeAttention(
  applicability: OperatingScopeApplicability | undefined,
  {
    fundAccountId,
    accountRequiredTo
  }: { fundAccountId?: string | null; accountRequiredTo?: string | null } = {}
): OperatingScopeAttentionItem[] {
  const items: OperatingScopeAttentionItem[] = [];
  for (const id of Object.keys(SCOPE_DIMENSION_LABELS) as AppShellOperatingScopeQueryKey[]) {
    const evidence = applicability?.[id];
    const label = SCOPE_DIMENSION_LABELS[id];
    if (evidence?.status === "required" && id === "runId") {
      const dataset = evidence.dataset ?? "this screen";
      items.push({
        id, kind: "required", label: `${label} required for ${dataset}`,
        actionLabel: "Choose run", detail: `Choose a run in the Strategy run field to view ${dataset}.`,
        focusTargetId: STRATEGY_RUN_LEDGER_RUN_SELECT_ID
      });
    } else if (evidence?.status === "required") {
      const dataset = evidence.dataset ?? "this screen";
      items.push({
        id, kind: "required", label: `${label} required for ${dataset}`,
        actionLabel: `Select ${label.toLowerCase()}`, detail: `Select a ${label.toLowerCase()} to view ${dataset}.`
      });
    } else if (evidence?.status === "unavailable") {
      const dataset = evidence.dataset ?? "this screen";
      items.push({
        id, kind: "unavailable", label: `Selected ${label.toLowerCase()} unavailable`,
        actionLabel: "Review scope", detail: `${label} scope unavailable for ${dataset}.`
      });
    }
  }
  const requiredTo = accountRequiredTo?.trim();
  // `all` spans every account, so it does not satisfy a need for one account.
  const account = fundAccountId?.trim();
  if (requiredTo && (!account || account.toLowerCase() === "all") && !items.some((item) => item.id === "fundAccountId")) {
    items.unshift({
      id: "fundAccountId", kind: "required", label: `Account required to ${requiredTo}`,
      actionLabel: "Select account", detail: `Select one fund account to ${requiredTo}.`
    });
  }
  return items;
}

function operatingScopeKeysForRoute(
  route: string,
  options: OperatingScopeRouteOptions = {}
): Set<AppShellOperatingScopeQueryKey> {
  const applicability = operatingScopeApplicabilityForRoute(route, options);
  return new Set((Object.keys(applicability) as AppShellOperatingScopeQueryKey[])
    .filter((key) => applicability[key].status === "applied"));
}

function workspaceTransportKeysForRoute(route: string): Set<AppShellOperatingScopeQueryKey> {
  const pathname = splitContinuityRoute(route).pathname;
  const workspaceKey = workspaceForPath(pathname).key;
  switch (workspaceKey) {
    case "data":
      return new Set(["symbol", "provider", "window"]);
    case "strategy":
      return new Set(["symbol", "runId", "provider", "window"]);
    case "trading":
    case "portfolio":
    case "accounting":
    case "reporting":
      return new Set(["symbol", "fundAccountId", "runId", "provider", "window"]);
    case "settings":
      return new Set(["fundAccountId", "provider"]);
  }
}

/**
 * The scope dimensions written into a route's URL: those supported by its links, plus Entity and
 * Fund, which are the top of the scope hierarchy and so travel in every link even where the screen
 * does not narrow by them (the bar shows them as retained there).
 */
function operatingScopeCarriedKeysForRoute(route: string): Set<AppShellOperatingScopeQueryKey> {
  const params = new URLSearchParams(route.split("#")[0].split("?")[1] ?? "");
  if (hasExplicitRecordScope(params)) return new Set();

  // Complete links cannot recover retained selections from recipient preferences.
  // Transport every dimension without changing the destination's filter applicability.
  const keys = params.get("scopeMode") === "complete"
    ? new Set<AppShellOperatingScopeQueryKey>(["symbol", "fundAccountId", "runId", "provider", "window"])
    : workspaceTransportKeysForRoute(route);
  keys.add("entityId");
  keys.add("fundId");
  // A destination owns its period and account. Do not describe a retained id as preserved
  // when the destination supplies a different selector, or merge an old end into a new range.
  if (hasPeriodSelector(params)) keys.delete("window");
  if (hasFundAccountAlias(route) && params.has("accountId")) keys.delete("fundAccountId");
  for (const key of keys) {
    if (params.has(key)) keys.delete(key);
  }
  return keys;
}

function appendSearchValue(route: string, key: string, value: string, preserveExisting = false): string {
  const hashIndex = route.indexOf("#");
  const routeWithoutHash = hashIndex >= 0 ? route.slice(0, hashIndex) : route;
  const hash = hashIndex >= 0 ? route.slice(hashIndex) : "";
  const searchIndex = routeWithoutHash.indexOf("?");
  const pathname = searchIndex >= 0 ? routeWithoutHash.slice(0, searchIndex) : routeWithoutHash;
  const params = new URLSearchParams(searchIndex >= 0 ? routeWithoutHash.slice(searchIndex) : "");
  if (preserveExisting && params.has(key)) {
    return route;
  }

  params.set(key, value);
  const nextSearch = params.toString();
  return `${pathname}${nextSearch ? `?${nextSearch}` : ""}${hash}`;
}

const operatingScopeQueryParamKeys = ["entityId", "fundId", "symbol", "fundAccountId", "runId", "provider", "from", "to", "date", "asOf"] as const;
