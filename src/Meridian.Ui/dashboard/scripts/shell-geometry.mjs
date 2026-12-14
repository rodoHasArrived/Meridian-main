// Shared workstation shell geometry: the budget the browser shell has to meet, the routine target
// it aims for, the viewports and standard routes it is measured on, and pure helpers that turn a
// measurement into issue lines. Plain ESM with no imports so Node scripts
// (scripts/dev/capture-web-screenshots.mjs, scripts/smoke-workstation.mjs) and vitest
// (src/test/shell-fixtures.ts) share one copy. Types are in shell-geometry.d.mts.

/** The laptop viewport the routine shell target is calibrated for. */
export const SHELL_GEOMETRY_TARGET_VIEWPORT = Object.freeze({ width: 1366, height: 768 });

/** Viewports the shell is measured on. 1279 is the widest narrow-workbench width. */
export const SHELL_GEOMETRY_VIEWPORTS = Object.freeze([
  Object.freeze({ id: "desktop", width: 1440, height: 1100 }),
  Object.freeze({ id: "laptop", ...SHELL_GEOMETRY_TARGET_VIEWPORT }),
  Object.freeze({ id: "narrow-workbench", width: 1279, height: 800 }),
  Object.freeze({ id: "compact", width: 1024, height: 768 })
]);

/**
 * The enforced budget. A breach fails a screenshot capture (issue kind "shell-geometry", which a
 * route may allow with a reason) and the workstation smoke. Calibrated conservatively above the
 * routine target so wrapped warnings, a stacked masthead or a degraded-mode banner do not fail a
 * capture, while a runaway masthead or a page that scrolls sideways does.
 */
export const SHELL_GEOMETRY_BUDGET = Object.freeze({
  mastheadMaxHeightPx: 112,
  workbenchMaxTopPx: 240,
  contentMaxTopPx: null,
  maxDocumentOverflowXPx: 1
});

/**
 * The routine target (report-only). Misses are recorded in capture and smoke manifests but never
 * fail a run: routine shell chrome (masthead, title row, scope row) stays near 176px tall at
 * 1366x768, so the workbench scroll region should start at or above 180px.
 */
export const SHELL_GEOMETRY_TARGET = Object.freeze({
  mastheadMaxHeightPx: 56,
  workbenchMaxTopPx: 64,
  contentMaxTopPx: 180,
  maxDocumentOverflowXPx: 0
});

/** One standard route per top-level workspace, plus Home and two dense shell cases. */
export const SHELL_STANDARD_ROUTES = Object.freeze([
  Object.freeze({ id: "home", path: "/", workspace: null }),
  Object.freeze({ id: "trading", path: "/trading", workspace: "Trading" }),
  Object.freeze({ id: "portfolio", path: "/portfolio", workspace: "Portfolio" }),
  Object.freeze({ id: "accounting", path: "/accounting", workspace: "Accounting" }),
  Object.freeze({ id: "accounting-ledger", path: "/accounting/ledger", workspace: "Accounting" }),
  Object.freeze({ id: "reporting", path: "/reporting", workspace: "Reporting" }),
  Object.freeze({ id: "strategy", path: "/strategy", workspace: "Strategy" }),
  Object.freeze({ id: "data", path: "/data", workspace: "Data" }),
  Object.freeze({ id: "data-quotes-options", path: "/data/quotes?view=options", workspace: "Data" }),
  Object.freeze({ id: "settings", path: "/settings", workspace: "Settings" })
]);

/** A budget with per-route overrides applied; unknown keys and non-numbers are ignored. */
export function resolveShellGeometryBudget(base = SHELL_GEOMETRY_BUDGET, overrides = undefined) {
  const resolved = { ...base };
  if (overrides && typeof overrides === "object") {
    for (const key of Object.keys(base)) {
      const value = overrides[key];
      if (value === null || (typeof value === "number" && Number.isFinite(value))) resolved[key] = value;
    }
  }
  return resolved;
}

const limitApplies = (limit) => typeof limit === "number" && Number.isFinite(limit);
const isMeasured = (value) => typeof value === "number" && Number.isFinite(value);

/**
 * Issue lines for a shell geometry probe against a budget, or [] when it fits. A missing masthead
 * or workbench is an issue whenever its limit applies; a null limit skips that measurement.
 */
export function describeShellGeometry(budget, probe) {
  if (!budget || !probe) return [];
  const issues = [];
  const check = (label, value, limit) => {
    if (!limitApplies(limit)) return;
    if (!isMeasured(value)) {
      issues.push(`${label} not found`);
    } else if (value > limit) {
      issues.push(`${label} ${Math.round(value)}px (limit ${limit}px)`);
    }
  };
  check("masthead height", probe.mastheadHeight, budget.mastheadMaxHeightPx);
  check("#workbench-content top", probe.workbenchTop, budget.workbenchMaxTopPx);
  check("workbench scroll region top", probe.contentTop, budget.contentMaxTopPx);
  if (limitApplies(budget.maxDocumentOverflowXPx) && isMeasured(probe.documentOverflowX)
    && probe.documentOverflowX > budget.maxDocumentOverflowXPx) {
    issues.push(`page scrolls sideways by ${Math.round(probe.documentOverflowX)}px (limit ${budget.maxDocumentOverflowXPx}px)`);
  }
  return issues;
}

/**
 * Measures the shell in the page. Self-contained so Playwright can serialize it for
 * `page.evaluate(measureShellGeometry)`; tests pass a document stand-in.
 */
export function measureShellGeometry(doc) {
  const root = doc ?? globalThis.document;
  const box = (selector) => {
    const element = root.querySelector(selector);
    return element && element.getClientRects().length > 0 ? element.getBoundingClientRect() : null;
  };
  const masthead = box(".workstation-masthead");
  const workbench = box("#workbench-content");
  const content = box("#workbench-content > .workbench-scroll");
  const html = root.documentElement;
  return {
    mastheadHeight: masthead ? masthead.height : null,
    workbenchTop: workbench ? workbench.top : null,
    contentTop: content ? content.top : null,
    documentOverflowX: html ? Math.max(0, html.scrollWidth - html.clientWidth) : null,
    viewportWidth: html ? html.clientWidth : null
  };
}
