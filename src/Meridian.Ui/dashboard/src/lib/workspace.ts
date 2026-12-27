import type { LegacyWorkspaceKey, WorkspaceKey, WorkspaceSummary } from "@/types";
import { WORKSPACE_DEFINITIONS } from "./workspace-catalog.generated";

export const WORKSPACES: WorkspaceSummary[] = WORKSPACE_DEFINITIONS.map((workspace) => ({
  key: workspace.key as WorkspaceKey,
  label: workspace.label,
  description: workspace.description,
  maturity: workspace.maturity
}));

export const LEGACY_WORKSPACE_ALIASES: Record<LegacyWorkspaceKey, WorkspaceKey> = {
  overview: "trading",
  research: "strategy",
  "data-operations": "data",
  governance: "accounting"
};

export const WORKSTATION_ROUTE_CATALOG = {
  today: "/today",
  trading: "/trading",
  tradingOrders: "/trading/orders",
  tradingPositions: "/trading/positions",
  tradingRisk: "/trading/risk",
  tradingReadiness: "/trading/readiness",
  portfolio: "/portfolio",
  portfolioAttribution: "/portfolio/attribution",
  portfolioAssetDetail: "/portfolio/asset-detail",
  portfolioBrokerageSync: "/portfolio/brokerage-sync",
  portfolioCashLadder: "/portfolio/cash-ladder",
  portfolioFamilyOffice: "/portfolio/family-office",
  portfolioHoldingsMigration: "/portfolio/holdings-migration",
  portfolioAccountActivity: "/portfolio/account-activity",
  portfolioTaxLots: "/portfolio/tax-lots",
  portfolioLoanBook: "/portfolio/loan-book",
  portfolioNav: "/portfolio/nav",
  portfolioObligations: "/portfolio/obligations",
  accounting: "/accounting",
  accountingClose: "/accounting/close",
  instrumentDossier: "/records/instrument/:id",
  dataImportStart: "/data/import/start",
  accountingConfigure: "/accounting/configure",
  accountingOperationsContinuity: "/accounting/operations-continuity",
  accountingEntitySetup: "/accounting/entity-setup",
  accountingLedger: "/accounting/ledger",
  accountingFactorPaydown: "/accounting/factor-paydown",
  accountingConsolidation: "/accounting/consolidation",
  accountingFundFees: "/accounting/fund-fees",
  accountingPriceChanges: "/accounting/price-changes",
  accountingFixedAssets: "/accounting/fixed-assets",
  accountingTrialBalanceLegacy: "/accounting/trial-balance",
  accountingAccountDetail: "/accounting/accounts/detail",
  accountingJournalEntries: "/accounting/journal-entries",
  accountingJournalEntryDetail: "/accounting/journal-entries/detail",
  accountingCapitalAccounts: "/accounting/capital-accounts",
  accountingCapitalCalls: "/accounting/capital-calls",
  accountingReconciliation: "/accounting/reconciliation",
  accountingExternalGlReconciliation: "/accounting/reconciliation/external-gl",
  accountingReconciliationMatch: "/accounting/reconciliation/match",
  accountingTrialBalanceFile: "/accounting/reconciliation/trial-balance-file",
  accountingStatementImport: "/accounting/statement-import",
  accountingMarginControl: "/accounting/margin-control",
  accountingCloseCalendar: "/accounting/close-calendar",
  accountingExceptions: "/accounting/exceptions",
  accountingSecurityMaster: "/accounting/security-master",
  accountingAssetDetail: "/accounting/security-master/detail",
  accountingApprovals: "/accounting/approvals",
  accountingApprovalInbox: "/accounting/approvals/inbox",
  accountingEvidenceLegacy: "/accounting/evidence",
  accountingEvidenceDetailLegacy: "/accounting/evidence/detail",
  reporting: "/reporting",
  reportingReportBuilder: "/reporting/report-builder",
  reportingLibrary: "/reporting/library",
  reportingRunParameters: "/reporting/run",
  reportingPreviewValidation: "/reporting/preview",
  reportingRunDetail: "/reporting/runs/detail",
  reportingScheduled: "/reporting/scheduled",
  reportingRunStatus: "/reporting/run-status",
  reportingOperationsRecord: "/reporting/operations-record",
  reportingReportPacks: "/reporting/report-packs",
  reportingEvidence: "/reporting/evidence",
  reportingExports: "/reporting/exports",
  reportingGovernance: "/reporting/governance",
  strategy: "/strategy",
  strategyDesigner: "/strategy/designer",
  strategyBuilder: "/strategy/builder",
  strategyFormulaWorkbenchLegacy: "/strategy/formula-workbench",
  strategyCoveredCall: "/strategy/covered-call",
  strategyPromotions: "/strategy/promotions",
  strategyLab: "/strategy/lab",
  strategyQuantLab: "/strategy/quant-lab",
  strategyRunLedger: "/strategy/run-ledger",
  strategyWorkspaces: "/strategy/workspaces",
  data: "/data",
  dataImport: "/data/import",
  dataProviders: "/data/providers",
  dataWatchlistLegacy: "/data/watchlist",
  dataQuotes: "/data/quotes",
  dataAlertsLegacy: "/data/alerts",
  dataEvidenceLegacy: "/data/evidence",
  dataBackfills: "/data/backfills",
  dataOperations: "/data/operations",
  dataAssurance: "/data/assurance",
  dataExports: "/data/exports",
  dataQuery: "/data/query",
  dataSecurityMasterLegacy: "/data/security-master",
  settings: "/settings",
  settingsPreferences: "/settings/preferences",
  settingsAccountingSystems: "/settings/accounting-systems",
  settingsBacktestCosts: "/settings/backtest-costs",
  settingsIntegrations: "/settings/integrations",
  settingsAccess: "/settings/access",
  settingsProviders: "/settings/providers",
  settingsDiagnostics: "/settings/diagnostics",
  settingsDiagnosticsAdvanced: "/settings/diagnostics/advanced",
  settingsFeatureCoverage: "/settings/feature-coverage",
  settingsAlpacaProviderGuidedSetup: "/settings/providers/alpaca/setup",
  settingsAlpacaProviderAdvanced: "/settings/providers/alpaca/advanced",
  settingsAlpacaProviderSetup: "/settings#alpaca-provider-setup",
  settingsBackendCapabilityCoverage: "/settings#backend-capability-coverage",
  settingsDiagnosticEndpoints: "/settings#diagnostic-endpoints"
} as const;

export type WorkstationRouteKey = keyof typeof WORKSTATION_ROUTE_CATALOG;
export type WorkstationRoutePath = (typeof WORKSTATION_ROUTE_CATALOG)[WorkstationRouteKey];
export type WorkstationRouteQueryValue = string | number | boolean | null | undefined;

/**
 * Exact routes owned by the shared Data workbench. Keeping this list next to the
 * typed catalog prevents an arbitrary `/data/*` path from silently rendering the
 * Data root view.
 */
export const DATA_WORKSTATION_SCREEN_ROUTES: readonly WorkstationRoutePath[] = [
  WORKSTATION_ROUTE_CATALOG.data,
  WORKSTATION_ROUTE_CATALOG.dataImport,
  WORKSTATION_ROUTE_CATALOG.dataProviders,
  WORKSTATION_ROUTE_CATALOG.dataBackfills,
  WORKSTATION_ROUTE_CATALOG.dataOperations,
  WORKSTATION_ROUTE_CATALOG.dataAssurance,
  WORKSTATION_ROUTE_CATALOG.dataExports,
  WORKSTATION_ROUTE_CATALOG.dataQuery
];

/**
 * Exact routes owned by the Trading, Portfolio and Strategy workbench screens (their route views).
 * Child routes these workspaces do not own fall through to the route-not-found state instead of
 * silently rendering the workspace overview. Dedicated screens (for example /portfolio/nav) are
 * mounted on their own routes in app.tsx.
 */
export const TRADING_WORKSTATION_SCREEN_ROUTES: readonly WorkstationRoutePath[] = [
  WORKSTATION_ROUTE_CATALOG.trading,
  WORKSTATION_ROUTE_CATALOG.tradingOrders,
  WORKSTATION_ROUTE_CATALOG.tradingPositions,
  WORKSTATION_ROUTE_CATALOG.tradingRisk
];

export const PORTFOLIO_WORKSTATION_SCREEN_ROUTES: readonly WorkstationRoutePath[] = [
  WORKSTATION_ROUTE_CATALOG.portfolio,
  WORKSTATION_ROUTE_CATALOG.portfolioAttribution,
  WORKSTATION_ROUTE_CATALOG.portfolioBrokerageSync
];

export const STRATEGY_WORKSTATION_SCREEN_ROUTES: readonly WorkstationRoutePath[] = [
  WORKSTATION_ROUTE_CATALOG.strategy,
  WORKSTATION_ROUTE_CATALOG.strategyPromotions,
  WORKSTATION_ROUTE_CATALOG.strategyLab
];

/** Exact, non-parameterized routes owned by the Settings workbench. */
export const SETTINGS_WORKSTATION_SCREEN_ROUTES: readonly WorkstationRoutePath[] = [
  WORKSTATION_ROUTE_CATALOG.settings,
  WORKSTATION_ROUTE_CATALOG.settingsPreferences,
  WORKSTATION_ROUTE_CATALOG.settingsAccountingSystems,
  WORKSTATION_ROUTE_CATALOG.settingsBacktestCosts,
  WORKSTATION_ROUTE_CATALOG.settingsIntegrations,
  WORKSTATION_ROUTE_CATALOG.settingsAccess,
  WORKSTATION_ROUTE_CATALOG.settingsProviders,
  WORKSTATION_ROUTE_CATALOG.settingsDiagnostics,
  WORKSTATION_ROUTE_CATALOG.settingsDiagnosticsAdvanced,
  WORKSTATION_ROUTE_CATALOG.settingsFeatureCoverage
];

/** Parameterized provider routes accepted by React Router and Settings route state. */
export const SETTINGS_PROVIDER_SCREEN_ROUTE_PATTERNS = [
  "/settings/providers/:providerId/setup",
  "/settings/providers/:providerId/advanced"
] as const;

/**
 * Routes whose screens have no data source wired yet — they render a permanent
 * "not connected" empty state (the Formula Workbench has no formula catalog
 * endpoint). They stay routable for deep links and legacy bookmarks, but are kept
 * out of primary navigation and the command palette so operators are not steered
 * into dead ends. Remove a route from this set when its read model lands.
 */
export const UNWIRED_WORKSTATION_ROUTES: ReadonlySet<string> = new Set<string>([
  // The Quant Lab formulas tab renders a hardcoded "not connected" card; the built
  // strategy-formula-workbench component has no formula-catalog endpoint behind it. Only the
  // formulas deep link is unwired — the Quant Lab route itself stays navigable.
  `${WORKSTATION_ROUTE_CATALOG.strategyQuantLab}?view=formulas`
]);

const WORKSPACE_ROOT_ROUTES: Record<WorkspaceKey, WorkstationRoutePath> = {
  trading: WORKSTATION_ROUTE_CATALOG.trading,
  portfolio: WORKSTATION_ROUTE_CATALOG.portfolio,
  accounting: WORKSTATION_ROUTE_CATALOG.accounting,
  reporting: WORKSTATION_ROUTE_CATALOG.reporting,
  strategy: WORKSTATION_ROUTE_CATALOG.strategy,
  data: WORKSTATION_ROUTE_CATALOG.data,
  settings: WORKSTATION_ROUTE_CATALOG.settings
};

export const WORKSTATION_PAGE_TAG_ROUTES: Record<string, WorkstationRoutePath> = {
  AccountPortfolio: WORKSTATION_ROUTE_CATALOG.portfolioBrokerageSync,
  AccountingShell: WORKSTATION_ROUTE_CATALOG.accounting,
  FundAccountingConfigure: WORKSTATION_ROUTE_CATALOG.accountingConfigure,
  OperationsContinuity: WORKSTATION_ROUTE_CATALOG.accountingOperationsContinuity,
  FundStructureSetup: WORKSTATION_ROUTE_CATALOG.accountingEntitySetup,
  OperationsClose: WORKSTATION_ROUTE_CATALOG.accountingOperationsContinuity,
  Backtest: WORKSTATION_ROUTE_CATALOG.strategy,
  Backfill: WORKSTATION_ROUTE_CATALOG.dataOperations,
  BrokerageSync: WORKSTATION_ROUTE_CATALOG.portfolioBrokerageSync,
  DataShell: WORKSTATION_ROUTE_CATALOG.data,
  DataOperationsShell: WORKSTATION_ROUTE_CATALOG.data,
  EvidenceWorkbench: WORKSTATION_ROUTE_CATALOG.reportingEvidence,
  FundExceptionWorkbench: WORKSTATION_ROUTE_CATALOG.accountingExceptions,
  FundAuditTrail: WORKSTATION_ROUTE_CATALOG.accounting,
  FundReconciliation: WORKSTATION_ROUTE_CATALOG.accountingReconciliation,
  FundReportPack: WORKSTATION_ROUTE_CATALOG.reportingReportPacks,
  FundTrialBalance: WORKSTATION_ROUTE_CATALOG.accountingLedger,
  FundJournalEntryWorkbench: WORKSTATION_ROUTE_CATALOG.accountingJournalEntries,
  CapitalAccountWorkbench: WORKSTATION_ROUTE_CATALOG.accountingCapitalAccounts,
  GovernanceShell: WORKSTATION_ROUTE_CATALOG.accounting,
  PortfolioFamilyOffice: WORKSTATION_ROUTE_CATALOG.portfolioFamilyOffice,
  PortfolioLoanBook: WORKSTATION_ROUTE_CATALOG.portfolioLoanBook,
  ObligationAgenda: WORKSTATION_ROUTE_CATALOG.portfolioObligations,
  PanelWorkspace: WORKSTATION_ROUTE_CATALOG.strategyWorkspaces,
  PortfolioShell: WORKSTATION_ROUTE_CATALOG.portfolio,
  ProviderHealth: WORKSTATION_ROUTE_CATALOG.dataProviders,
  ProviderTrust: WORKSTATION_ROUTE_CATALOG.dataProviders,
  ResearchShell: WORKSTATION_ROUTE_CATALOG.strategy,
  ReportLineProvenanceExplorer: WORKSTATION_ROUTE_CATALOG.reportingEvidence,
  ReportingShell: WORKSTATION_ROUTE_CATALOG.reporting,
  ReportPackApproval: WORKSTATION_ROUTE_CATALOG.reportingReportPacks,
  RunRisk: WORKSTATION_ROUTE_CATALOG.tradingReadiness,
  SecurityMaster: WORKSTATION_ROUTE_CATALOG.accountingSecurityMaster,
  SettingsShell: WORKSTATION_ROUTE_CATALOG.settings,
  StrategyRuns: WORKSTATION_ROUTE_CATALOG.strategy,
  StrategyShell: WORKSTATION_ROUTE_CATALOG.strategy,
  TradingReadiness: WORKSTATION_ROUTE_CATALOG.tradingReadiness,
  TradingReadinessConsole: WORKSTATION_ROUTE_CATALOG.tradingReadiness,
  TradingShell: WORKSTATION_ROUTE_CATALOG.trading
};

export function workspacePath(key: WorkspaceKey) {
  return WORKSPACE_ROOT_ROUTES[key];
}

export function workstationRoute(key: WorkstationRouteKey): WorkstationRoutePath {
  return WORKSTATION_ROUTE_CATALOG[key];
}

export function workstationRouteWithQuery(
  key: WorkstationRouteKey,
  query: Record<string, WorkstationRouteQueryValue>
): string {
  return appendRouteQuery(WORKSTATION_ROUTE_CATALOG[key], query);
}

export function appendRouteQuery(
  route: string,
  query: Record<string, WorkstationRouteQueryValue>
): string {
  const hashIndex = route.indexOf("#");
  const routeWithoutHash = hashIndex >= 0 ? route.slice(0, hashIndex) : route;
  const hash = hashIndex >= 0 ? route.slice(hashIndex) : "";
  const searchIndex = routeWithoutHash.indexOf("?");
  const pathname = searchIndex >= 0 ? routeWithoutHash.slice(0, searchIndex) : routeWithoutHash;
  const params = new URLSearchParams(searchIndex >= 0 ? routeWithoutHash.slice(searchIndex) : "");

  Object.entries(query).forEach(([key, value]) => {
    if (value === null || value === undefined) {
      return;
    }

    params.set(key, String(value));
  });

  const search = params.toString().replace(/\+/g, "%20");
  return `${pathname}${search ? `?${search}` : ""}${hash}`;
}

export function workstationRouteWithHash(key: WorkstationRouteKey, hashTarget: string): string {
  const target = hashTarget.trim().replace(/^#/, "");
  return target ? `${WORKSTATION_ROUTE_CATALOG[key]}#${target}` : WORKSTATION_ROUTE_CATALOG[key];
}

export function settingsProviderConnectionRoute(providerId: string): string {
  return workstationRouteWithHash("settings", `provider-${providerId}-connection`);
}

export function settingsProviderSetupRoute(providerId: string): string {
  return `/settings/providers/${encodeURIComponent(providerId.trim().toLowerCase())}/setup`;
}

export function settingsProviderAdvancedRoute(providerId: string): string {
  return `/settings/providers/${encodeURIComponent(providerId.trim().toLowerCase())}/advanced`;
}

/**
 * Opens the Strategy promotion view comparing these runs, e.g.
 * `/strategy/promotions?compare=run-a,run-b`. The view compares them through the scoped compare read.
 */
export function strategyRunComparisonPath(runIds: readonly string[]) {
  return workstationRouteWithQuery("strategyPromotions", { compare: runIds.join(",") });
}

export function evidenceWorkbenchPath(subjectKind: string, subjectId: string) {
  return workstationRouteWithQuery("reportingEvidence", {
    subjectKind,
    subjectId
  });
}

/**
 * Canonical path into the Market Data desk, which hosts the live-quote, watchlist, and price-alert
 * panels as tabs on one route. In-app callers resolve through here rather than naming the retired
 * `/data/watchlist` and `/data/alerts` paths: those stay mounted as redirects for external
 * bookmarks and for activity-ledger entries already persisted with the old strings, but a fresh
 * link should land on the desk directly instead of bouncing through a redirect.
 */
export function marketDataDeskPath(
  view: "quotes" | "watchlist" | "alerts" | "options",
  query: Record<string, WorkstationRouteQueryValue> = {}
): string {
  return workstationRouteWithQuery("dataQuotes", {
    ...query,
    view: view === "quotes" ? null : view
  });
}

export function workflowTargetPath(
  targetPageTag: string | null | undefined,
  workspaceId: string | null | undefined
) {
  const evidenceRoute = evidenceWorkbenchPathFromPageTag(targetPageTag);
  if (evidenceRoute) {
    return evidenceRoute;
  }

  const normalizedPageTag = normalizeParameterizedPageTag(targetPageTag);
  const tagRoute = normalizedPageTag ? WORKSTATION_PAGE_TAG_ROUTES[normalizedPageTag] : undefined;
  if (tagRoute) {
    return tagRoute;
  }

  const workspaceKey = workspaceKeyFromId(workspaceId);
  return workspaceKey ? workspacePath(workspaceKey) : "/trading";
}

function evidenceWorkbenchPathFromPageTag(targetPageTag: string | null | undefined): string | null {
  const trimmed = targetPageTag?.trim();
  if (!trimmed) {
    return null;
  }

  const separatorIndex = trimmed.indexOf(":");
  if (separatorIndex < 0) {
    return null;
  }

  const prefix = trimmed.slice(0, separatorIndex).trim();
  if (prefix.toLowerCase() !== "evidenceworkbench") {
    return null;
  }

  const subject = trimmed.slice(separatorIndex + 1).trim().replace(/^\/+/, "");
  const subjectSeparatorIndex = subject.indexOf("/");
  if (subjectSeparatorIndex < 0) {
    return WORKSTATION_ROUTE_CATALOG.reportingEvidence;
  }

  const subjectKind = subject.slice(0, subjectSeparatorIndex).trim();
  const subjectId = subject.slice(subjectSeparatorIndex + 1).trim();
  return subjectKind && subjectId
    ? evidenceWorkbenchPath(subjectKind, subjectId)
    : WORKSTATION_ROUTE_CATALOG.reportingEvidence;
}

function normalizeParameterizedPageTag(targetPageTag: string | null | undefined): string | null {
  const trimmed = targetPageTag?.trim();
  if (!trimmed) {
    return null;
  }

  const separatorIndex = trimmed.indexOf(":");
  if (separatorIndex < 0) {
    return trimmed;
  }

  const prefix = trimmed.slice(0, separatorIndex).trim();
  return prefix.toLowerCase() === "evidenceworkbench" ? "EvidenceWorkbench" : trimmed;
}

export function normalizeLocalWorkstationRoute(route: string | null | undefined): string | null {
  const trimmed = route?.trim();
  if (!trimmed) {
    return null;
  }

  const localRoute = trimmed.startsWith("/workstation/")
    ? trimmed.slice("/workstation".length)
    : trimmed;

  if (!localRoute.startsWith("/") || localRoute.startsWith("//") || localRoute.startsWith("/api/")) {
    return null;
  }

  const { pathname, search, hash } = splitRouteParts(localRoute);
  const canonicalRoute = legacyWorkspaceRedirect(pathname, search, hash) ?? `${pathname}${search}${hash}`;
  const routeWorkspace = firstPathSegment(canonicalRoute);
  if (pathname === "/today" || /^\/records\/instrument\/[^/]+$/.test(pathname)) return canonicalRoute;
  if (!routeWorkspace || !isWorkspaceKey(routeWorkspace)) {
    return null;
  }

  return canonicalRoute;
}

export function workspaceForKey(key: WorkspaceKey): WorkspaceSummary {
  return WORKSPACES.find((workspace) => workspace.key === key) ?? WORKSPACES[0];
}

export function canonicalizeWorkspaceSummaries(workspaces: WorkspaceSummary[]): WorkspaceSummary[] {
  const inputByKey = new Map(workspaces.map((workspace) => [workspace.key, workspace]));

  return WORKSPACES
    .filter((workspace) => inputByKey.has(workspace.key))
    .map((workspace) => ({
      ...workspace,
      maturity: inputByKey.get(workspace.key)?.maturity ?? workspace.maturity
    }));
}

export function workspaceForPath(pathname: string): WorkspaceSummary {
  return workspaceForKey(normalizeWorkspacePath(pathname));
}

export const WORKSTATION_ROUTE_SEGMENT_LABELS: Readonly<Record<string, string>> = {
  // Names match the sidebar's primary destination names (see workstation-features.ts).
  alerts: "Alerts",
  approvals: "Approvals",
  assurance: "Storage assurance",
  backfills: "Backfill queue",
  builder: "Builder",
  "asset-detail": "Asset Detail",
  "accounting-systems": "Accounting Systems",
  "backtest-costs": "Backtest Costs",
  "capital-accounts": "Capital Accounts",
  configure: "Configure",
  "covered-call": "Covered Call",
  designer: "Designer",
  diagnostics: "Diagnostics",
  "entity-setup": "Entity Setup",
  evidence: "Evidence",
  exceptions: "Exceptions",
  "family-office": "Family Office",
  import: "Import data",
  "journal-entries": "Journal Entries",
  ledger: "Ledger Explorer",
  nav: "NAV",
  "factor-paydown": "Factor Paydown",
  consolidation: "Consolidation",
  "run-ledger": "Run Ledger Explorer",
  workspaces: "Panel workspaces",
  operations: "Ingestion operations",
  "operations-continuity": "Operations Continuity",
  "operations-record": "Operations Record",
  exports: "Exports",
  providers: "Providers",
  preferences: "Preferences",
  "quant-lab": "Quant Lab",
  query: "SQL query",
  quotes: "Market data",
  readiness: "Readiness",
  reconciliation: "Reconciliation",
  "report-packs": "Report Packs",
  run: "Run Report",
  "run-status": "Run Status",
  scheduled: "Scheduled Reports",
  "security-master": "Security Master",
  "statement-import": "Import Statement",
  watchlist: "Watchlist"
};

/**
 * Views of one route that the sidebar lists as their own destination. The page heading names the
 * view the operator opened, not the route that hosts it.
 */
const WORKSTATION_ROUTE_VIEW_LABELS: Readonly<Record<string, Readonly<Record<string, string>>>> = {
  "/data/quotes": { options: "Options screening" }
};

/**
 * Task names for nested routes whose segment join reads like a file path ("Import data / Start").
 * The page heading names the task the operator is doing on that route.
 */
export const WORKSTATION_ROUTE_TASK_TITLES: Readonly<Record<string, string>> = {
  "/accounting/accounts/detail": "Account detail",
  "/accounting/approvals/inbox": "Approvals inbox",
  "/accounting/evidence/detail": "Evidence detail",
  "/accounting/journal-entries/detail": "Journal entry",
  "/accounting/reconciliation/match": "Match reconciliation",
  "/accounting/security-master/detail": "Security detail",
  "/reporting/runs/detail": "Report run",
  "/data/import/start": "Start import",
  "/settings/diagnostics/advanced": "Advanced diagnostics"
};

const WORKSTATION_ROUTE_TASK_TITLE_PATTERNS: ReadonlyArray<readonly [RegExp, string]> = [
  [/^\/settings\/providers\/[^/]+\/setup$/, "Provider setup"],
  [/^\/settings\/providers\/[^/]+\/advanced$/, "Advanced provider settings"]
];

export function resolveWorkstationRouteTaskTitle(pathname: string): string | null {
  const normalized = pathname.replace(/^\/workstation(?=\/)/, "").replace(/\/+$/, "") || "/";
  return WORKSTATION_ROUTE_TASK_TITLES[normalized]
    ?? WORKSTATION_ROUTE_TASK_TITLE_PATTERNS.find(([pattern]) => pattern.test(normalized))?.[1]
    ?? null;
}

export function resolveWorkstationRouteBreadcrumbLabel(pathname: string, workspace: WorkspaceSummary, search = ""): string {
  if (pathname.startsWith("/records/instrument/")) return "Instrument dossier";
  if (pathname === "/today") return "Today";
  const taskTitle = resolveWorkstationRouteTaskTitle(pathname);
  if (taskTitle) return taskTitle;
  const view = new URLSearchParams(search).get("view");
  const viewLabel = view ? WORKSTATION_ROUTE_VIEW_LABELS[pathname.replace(/\/+$/, "")]?.[view] : undefined;
  if (viewLabel) {
    return viewLabel;
  }
  const segments = pathname.split("/").filter(Boolean);
  const routeSegments = segments[0] === workspace.key ? segments.slice(1) : segments.slice(2);
  if (routeSegments.length === 0) {
    return workspace.label;
  }

  return routeSegments.map(formatWorkstationRouteSegmentLabel).join(" / ");
}

export function formatWorkstationRouteSegmentLabel(segment: string): string {
  return WORKSTATION_ROUTE_SEGMENT_LABELS[segment] ?? segment.split("-").map((part) => (
    part.length > 0 ? `${part[0].toUpperCase()}${part.slice(1)}` : part
  )).join(" ");
}

export function normalizeWorkspacePath(pathname: string): WorkspaceKey {
  const segments = pathSegments(pathname);
  const firstSegment = segments[0] ?? null;
  if (!firstSegment) {
    return "trading";
  }

  if (firstSegment === "data" && segments[1] === "security-master") {
    return "accounting";
  }

  if (firstSegment === "records" && segments[1] === "instrument") return "portfolio";

  if (isWorkspaceKey(firstSegment)) {
    return firstSegment;
  }

  if (isLegacyWorkspaceKey(firstSegment)) {
    return LEGACY_WORKSPACE_ALIASES[firstSegment];
  }

  return "trading";
}

export function isWorkspacePathActive(pathname: string, key: WorkspaceKey): boolean {
  return normalizeWorkspacePath(pathname) === key;
}

export function legacyWorkspaceRedirect(pathname: string, search = "", hash = ""): string | null {
  const firstSegment = firstPathSegment(pathname);
  if (!firstSegment) {
    return null;
  }

  if (firstSegment === "data" && pathSegments(pathname)[1] === "security-master") {
    const suffix = pathname.slice(WORKSTATION_ROUTE_CATALOG.dataSecurityMasterLegacy.length);
    return `${WORKSTATION_ROUTE_CATALOG.accountingSecurityMaster}${suffix}${search}${hash}`;
  }

  if (firstSegment === "accounting" && pathSegments(pathname)[1] === "trial-balance") {
    return `${WORKSTATION_ROUTE_CATALOG.accountingLedger}${withSearchParam(search, "view", "trial-balance")}${hash}`;
  }

  if (firstSegment === "accounting" && pathSegments(pathname)[1] === "evidence") {
    if (pathSegments(pathname)[2] === "detail") {
      const params = new URLSearchParams(search);
      const evidenceId = params.get("evidenceId");
      if (evidenceId) {
        params.delete("evidenceId");
        params.set("subjectKind", "evidence");
        params.set("subjectId", evidenceId);
      }
      const nextSearch = params.toString();
      return `${WORKSTATION_ROUTE_CATALOG.reportingEvidence}${nextSearch ? `?${nextSearch}` : ""}${hash}`;
    }
    const suffix = pathname.slice(WORKSTATION_ROUTE_CATALOG.accountingEvidenceLegacy.length);
    return `${WORKSTATION_ROUTE_CATALOG.reportingEvidence}${suffix}${search}${hash}`;
  }

  if (firstSegment === "data" && pathSegments(pathname)[1] === "evidence") {
    const suffix = pathname.slice(WORKSTATION_ROUTE_CATALOG.dataEvidenceLegacy.length);
    return `${WORKSTATION_ROUTE_CATALOG.reportingEvidence}${suffix}${search}${hash}`;
  }

  if (firstSegment === "data" && pathSegments(pathname)[1] === "watchlist") {
    return `${WORKSTATION_ROUTE_CATALOG.dataQuotes}${withSearchParam(search, "view", "watchlist")}${hash}`;
  }

  if (firstSegment === "data" && pathSegments(pathname)[1] === "alerts") {
    return `${WORKSTATION_ROUTE_CATALOG.dataQuotes}${withSearchParam(search, "view", "alerts")}${hash}`;
  }

  if (firstSegment === "strategy" && pathSegments(pathname)[1] === "formula-workbench") {
    return `${WORKSTATION_ROUTE_CATALOG.strategyQuantLab}${withSearchParam(search, "view", "formulas")}${hash}`;
  }

  if (firstSegment === "data-operations" && pathSegments(pathname)[1] === "backfills") {
    // The legacy Backfill queue lands on the mounted Backfill queue view, not Ingestion operations.
    const suffix = pathname.slice("/data-operations/backfills".length);
    return `${WORKSTATION_ROUTE_CATALOG.dataBackfills}${suffix}${search}${hash}`;
  }

  if (firstSegment === "overview") {
    const suffix = pathname.slice("/overview".length);
    return suffix.length === 0 || suffix === "/"
      ? `/${search}${hash}`
      : `${workspacePath(LEGACY_WORKSPACE_ALIASES[firstSegment])}${suffix}${search}${hash}`;
  }

  if (!isLegacyWorkspaceKey(firstSegment)) {
    return null;
  }

  const suffix = pathname.slice(`/${firstSegment}`.length);
  return `${workspacePath(LEGACY_WORKSPACE_ALIASES[firstSegment])}${suffix}${search}${hash}`;
}

/** Merge one extra query parameter into an existing `?…` search string. */
function withSearchParam(search: string, key: string, value: string): string {
  const params = new URLSearchParams(search);
  params.set(key, value);
  return `?${params.toString()}`;
}

function firstPathSegment(pathname: string): string | null {
  return pathSegments(pathname)[0] ?? null;
}

function pathSegments(pathname: string): string[] {
  return pathname.split(/[/?#]/).filter(Boolean);
}

function splitRouteParts(route: string): { pathname: string; search: string; hash: string } {
  const hashIndex = route.indexOf("#");
  const routeWithoutHash = hashIndex >= 0 ? route.slice(0, hashIndex) : route;
  const hash = hashIndex >= 0 ? route.slice(hashIndex) : "";
  const searchIndex = routeWithoutHash.indexOf("?");
  return {
    pathname: searchIndex >= 0 ? routeWithoutHash.slice(0, searchIndex) : routeWithoutHash,
    search: searchIndex >= 0 ? routeWithoutHash.slice(searchIndex) : "",
    hash
  };
}

function isWorkspaceKey(value: string): value is WorkspaceKey {
  return WORKSPACES.some((workspace) => workspace.key === value);
}

function isLegacyWorkspaceKey(value: string): value is LegacyWorkspaceKey {
  return Object.prototype.hasOwnProperty.call(LEGACY_WORKSPACE_ALIASES, value);
}

function workspaceKeyFromId(workspaceId: string | null | undefined): WorkspaceKey | null {
  const normalized = workspaceId?.trim().toLowerCase();
  if (!normalized) {
    return null;
  }

  if (isWorkspaceKey(normalized)) {
    return normalized;
  }

  return isLegacyWorkspaceKey(normalized) ? LEGACY_WORKSPACE_ALIASES[normalized] : null;
}
