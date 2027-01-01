import { AMOUNT_PASSPORT_FRAGMENT_PREFIX } from "@/lib/amount-passport-api";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { resolveWorkstationRoutePresentation, type WorkstationRoutePresentation } from "@/lib/workstation-route-presentation";
import { VIEW_STATE_QUERY_KEY } from "@/lib/view-state-envelope";
import { REPORTING_WORK_SELECTION_PARAM } from "@/components/meridian/reporting-hub.selection";
import { CHOICES_QUERY_KEYS } from "@/screens/portfolio-choices.form";
import { LOSS_STUDY_QUERY_KEYS } from "@/screens/portfolio-loss-study.form";
import { PERIOD_REPLAY_QUERY_KEYS } from "@/screens/portfolio-period-replay.form";
import { RISK_STUDY_QUERY_KEY } from "@/screens/portfolio-risk-study-key";
import { SCENARIO_QUERY_KEYS } from "@/screens/portfolio-scenario.form";
import { RECONCILIATION_VIEW_QUERY_KEYS } from "@/screens/reconciliation-view-state";

export interface AppShellRouteFocusState {
  routeKey: string;
  announcement: string;
  documentTitle: string;
  targetElementId: string | null;
  fallbackElementId: string;
}

export function buildRouteFocusState(
  pathname: string,
  search: string,
  hash: string,
  presentation: WorkstationRoutePresentation = resolveWorkstationRoutePresentation(pathname, search, hash)
): AppShellRouteFocusState {
  // Page first ("Orders - Trading - Meridian") so browser tabs stay distinguishable; the title and
  // announcement come from the same route presentation the header heading and breadcrumb read.
  const anchor = hash.startsWith(AMOUNT_PASSPORT_FRAGMENT_PREFIX) ? "" : hash;
  const targetElementId = normalizeHashTarget(anchor);
  const targetLabel = targetElementId ? formatHashTargetLabel(targetElementId) : null;

  return {
    routeKey: `${pathname}${routeFocusSearch(pathname, search)}${anchor}`,
    announcement: targetLabel
      ? `${presentation.announcement} Jumping to ${targetLabel}.`
      : presentation.announcement,
    documentTitle: presentation.documentTitle,
    targetElementId,
    fallbackElementId: "workbench-content"
  };
}

function routeFocusSearch(pathname: string, search: string): string {
  const normalizedPath = pathname.replace(/\/$/, "").toLowerCase() || "/";
  // Local research selectors must not steal focus from an editor, revision picker or drawer.
  if (normalizedPath === WORKSTATION_ROUTE_CATALOG.strategyLibrary) {
    const params = new URLSearchParams(search);
    for (const key of ["inspector", "researchFrom", "researchTo", "dataset", "benchmark", "instrument", "timestamp",
      "attemptId", "experimentId", "projectId", "compare", "selectedRun", "evidenceId"]) params.delete(key);
    return params.size ? "?" + params : "";
  }
  const isReporting = normalizedPath === WORKSTATION_ROUTE_CATALOG.reporting;
  const isPortfolio = normalizedPath === WORKSTATION_ROUTE_CATALOG.portfolio;
  const isFamilyOffice = normalizedPath === WORKSTATION_ROUTE_CATALOG.portfolioFamilyOffice;
  const isMarketData = normalizedPath === WORKSTATION_ROUTE_CATALOG.dataQuotes;
  const isIncomeComparison = normalizedPath === WORKSTATION_ROUTE_CATALOG.reportingRunStatus
    || normalizedPath === WORKSTATION_ROUTE_CATALOG.reportingRunDetail;
  const isLedger = normalizedPath === WORKSTATION_ROUTE_CATALOG.accountingLedger;
  const isReconciliation = normalizedPath === WORKSTATION_ROUTE_CATALOG.accountingReconciliation
    || normalizedPath === WORKSTATION_ROUTE_CATALOG.accountingExceptions;
  const taskKeys = normalizedPath === WORKSTATION_ROUTE_CATALOG.strategy
    ? ["strategyRun", "strategyTask"]
    : normalizedPath === WORKSTATION_ROUTE_CATALOG.data
      ? ["dataJob", "dataTask"]
      : normalizedPath === WORKSTATION_ROUTE_CATALOG.settings
        ? ["settingsTask"] : [];
  const isCloseHub = normalizedPath === "/accounting/close";
  const isToday = normalizedPath === "/today" || normalizedPath === "/";
  if (!isCloseHub && !isToday && !isReporting && !isPortfolio && !isFamilyOffice && !isMarketData && !isReconciliation && !isIncomeComparison && !isLedger && taskKeys.length === 0) return search;

  // Queue selection, search, and table controls stay in their current workbench.
  // Treating screen-local URL state as navigation would steal the control/row focus.
  const params = new URLSearchParams(search);
  if (isCloseHub || isToday) {
    for (const key of isCloseHub ? ["closeTab", "closeTasks", "workflowId", "reconciliationBreak"] : ["source", "view", "todayPriority"]) params.delete(key);
  } else if (taskKeys.length > 0) {
    for (const key of taskKeys) {
      params.delete(key);
      params.delete(`${key}Search`);
    }
  } else if (isIncomeComparison) {
    // The retained comparison and support sheet share this screen. In particular,
    // opening/closing support must leave focus restoration to the sheet rather
    // than navigating focus to the workbench. Host runId and financial scope stay.
    for (const key of ["incomeBaseline", "incomeCurrent", "incomeGrid", "incomeMetric", "incomeComparison", "incomeContribution"]) {
      params.delete(key);
    }
  } else if (isReconciliation) {
    for (const key of RECONCILIATION_VIEW_QUERY_KEYS) {
      params.delete(key);
    }
  } else if (isFamilyOffice) {
    params.delete("ownershipNode");
  } else if (isLedger) {
    for (const key of ["accountRow", "accountBasis", "accountBook", "accountPeriod", "ledgerSearch", "ledgerSort"]) {
      params.delete(key);
    }
  } else {
    params.delete(isReporting ? REPORTING_WORK_SELECTION_PARAM : VIEW_STATE_QUERY_KEY);
    if (isPortfolio) {
      for (const key of [RISK_STUDY_QUERY_KEY, ...LOSS_STUDY_QUERY_KEYS, ...PERIOD_REPLAY_QUERY_KEYS, ...SCENARIO_QUERY_KEYS, ...CHOICES_QUERY_KEYS]) params.delete(key);
    }
  }
  const focusSearch = params.toString();
  return focusSearch ? `?${focusSearch}` : "";
}

function normalizeHashTarget(hash: string): string | null {
  if (!hash.startsWith("#") || hash.length <= 1) {
    return null;
  }

  try {
    return decodeURIComponent(hash.slice(1));
  } catch {
    return hash.slice(1);
  }
}

function formatHashTargetLabel(targetElementId: string): string {
  return targetElementId
    .split(/[-_\s]+/)
    .filter(Boolean)
    .join(" ")
    .toLowerCase();
}
