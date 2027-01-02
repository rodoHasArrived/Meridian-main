import { matchPath } from "react-router-dom";
import type { WorkspaceKey } from "@/types";
import {
  DATA_WORKSTATION_SCREEN_ROUTES,
  PORTFOLIO_WORKSTATION_SCREEN_ROUTES,
  SETTINGS_PROVIDER_SCREEN_ROUTE_PATTERNS,
  SETTINGS_WORKSTATION_SCREEN_ROUTES,
  STRATEGY_WORKSTATION_SCREEN_ROUTES,
  TRADING_WORKSTATION_SCREEN_ROUTES,
  normalizeWorkspacePath,
  resolveWorkstationRouteBreadcrumbLabel,
  workspaceForKey,
  workspacePath
} from "@/lib/workspace";
import { WORKSPACE_NAVIGATION_FEATURES } from "@/lib/workstation-features";

/** The workstation's front door. Not an eighth workspace: it ranks work across all seven. */
export const DAILY_CONTROL_TOWER_LABEL = "Daily Control Tower";
/** The sidebar, breadcrumb and browser tab name for the Daily Control Tower. */
export const DAILY_CONTROL_TOWER_NAVIGATION_LABEL = "Today";
/** Page name for a route the workstation does not mount. */
export const ROUTE_NOT_FOUND_LABEL = "Route not found";
export const DAILY_CONTROL_TOWER_DESCRIPTION =
  "Ranked operator decisions across Trading, Portfolio, Accounting, Reporting, Strategy, Data, and Settings.";

/**
 * How the shell names the route the operator is on. The document title, the route announcement,
 * the header heading, the breadcrumb, the Suspense fallback and the route-error context all read
 * this one value so they cannot drift apart.
 */
export interface WorkstationRoutePresentation {
  /** The owning workspace, or null on the Daily Control Tower. */
  workspaceKey: WorkspaceKey | null;
  workspaceLabel: string | null;
  /** The page heading. */
  pageTitle: string;
  /** The short name the sidebar and breadcrumb use for this page. */
  navigationLabel: string;
  /** "Page - Workspace - Meridian", or "Workspace - Meridian" on a workspace root. */
  documentTitle: string;
  /** Screen-reader announcement for the route ("Page, Workspace loaded."). */
  announcement: string;
  isHome: boolean;
  /** A record detail route (".../detail" or an instrument dossier) rather than a destination. */
  isDetail: boolean;
  /** No mounted route matches: the shell renders the route-not-found state. */
  isNotFound: boolean;
}

/**
 * Every route pattern the shell's <Routes> mounts (app.tsx), other than the catch-all "*" that
 * renders NotFoundScreen. app.test keeps this list in step with app.tsx so the title and
 * announcement for an unmounted path say "Route not found" instead of inventing a page name.
 */
export const WORKSTATION_MOUNTED_ROUTE_PATTERNS: readonly string[] = [
  "/",
  "/today",
  "/records/instrument/:id",
  "/trading/readiness",
  ...TRADING_WORKSTATION_SCREEN_ROUTES,
  "/portfolio/family-office",
  "/portfolio/holdings-migration",
  "/portfolio/account-activity",
  "/portfolio/tax-lots",
  "/portfolio/loan-book",
  "/portfolio/obligations",
  "/portfolio/nav",
  "/portfolio/cash-ladder",
  "/portfolio/asset-detail",
  ...PORTFOLIO_WORKSTATION_SCREEN_ROUTES,
  "/accounting/*",
  "/reporting/*",
  "/strategy/covered-call",
  "/strategy/library",
  "/strategy/builder",
  "/strategy/designer",
  "/strategy/formula-workbench",
  "/strategy/quant-lab",
  "/strategy/run-ledger",
  "/strategy/workspaces",
  ...STRATEGY_WORKSTATION_SCREEN_ROUTES,
  "/data/import/start",
  "/data/quotes",
  "/data/watchlist",
  "/data/alerts",
  "/data/evidence",
  "/data/security-master",
  "/data/security-master/*",
  ...DATA_WORKSTATION_SCREEN_ROUTES,
  ...SETTINGS_WORKSTATION_SCREEN_ROUTES,
  ...SETTINGS_PROVIDER_SCREEN_ROUTE_PATTERNS,
  "/overview/*",
  "/research/*",
  "/data-operations/*",
  "/governance/*"
];

export function isMountedWorkstationRoute(pathname: string): boolean {
  const normalized = normalizePathname(pathname);
  return WORKSTATION_MOUNTED_ROUTE_PATTERNS.some((pattern) => matchPath({ path: pattern, end: true }, normalized) !== null);
}

export function isWorkstationHomePath(pathname: string): boolean {
  const normalized = normalizePathname(pathname);
  return normalized === "/" || normalized === "/today";
}

export function resolveWorkstationRoutePresentation(
  pathname: string,
  search = "",
  // Accepted so callers can pass the whole location; the hash never renames the page.
  _hash = ""
): WorkstationRoutePresentation {
  const normalizedPath = normalizePathname(pathname);
  if (isWorkstationHomePath(normalizedPath)) {
    return {
      workspaceKey: null,
      workspaceLabel: null,
      pageTitle: DAILY_CONTROL_TOWER_LABEL,
      navigationLabel: DAILY_CONTROL_TOWER_NAVIGATION_LABEL,
      documentTitle: `${DAILY_CONTROL_TOWER_NAVIGATION_LABEL} - Meridian`,
      announcement: `${DAILY_CONTROL_TOWER_NAVIGATION_LABEL} loaded.`,
      isHome: true,
      isDetail: false,
      isNotFound: false
    };
  }

  const workspace = workspaceForKey(normalizeWorkspacePath(normalizedPath));
  if (!isMountedWorkstationRoute(normalizedPath)) {
    // Do not name a page that does not exist: the tab, heading and announcement agree with the
    // route-not-found state the body renders.
    return {
      workspaceKey: workspace.key,
      workspaceLabel: workspace.label,
      pageTitle: ROUTE_NOT_FOUND_LABEL,
      navigationLabel: ROUTE_NOT_FOUND_LABEL,
      documentTitle: `${ROUTE_NOT_FOUND_LABEL} - ${workspace.label} - Meridian`,
      announcement: `${ROUTE_NOT_FOUND_LABEL}.`,
      isHome: false,
      isDetail: false,
      isNotFound: true
    };
  }

  const pageLabel = resolveNavigationLabel(normalizedPath, search, workspace.key)
    ?? resolveWorkstationRouteBreadcrumbLabel(normalizedPath, workspace, search);
  const parts = pageLabel === workspace.label ? [workspace.label] : [pageLabel, workspace.label];

  return {
    workspaceKey: workspace.key,
    workspaceLabel: workspace.label,
    pageTitle: pageLabel,
    navigationLabel: pageLabel,
    documentTitle: `${parts.join(" - ")} - Meridian`,
    announcement: `${parts.join(", ")} loaded.`,
    isHome: false,
    isDetail: /\/detail$/.test(normalizedPath) || normalizedPath.startsWith("/records/instrument/"),
    isNotFound: false
  };
}

/**
 * The sidebar name of a destination route, or null when the path is a workspace root or not a
 * sidebar destination. Breadcrumbs only link ancestors this returns a name for, so every parent
 * crumb is a real, implemented route.
 */
export function resolveWorkstationDestinationLabel(pathname: string): string | null {
  const normalized = normalizePathname(pathname);
  if (isWorkstationHomePath(normalized) || !isMountedWorkstationRoute(normalized)) return null;
  const workspace = workspaceForKey(normalizeWorkspacePath(normalized));
  return resolveNavigationLabel(normalized, "", workspace.key);
}

/**
 * The sidebar's primary name for a destination, so the heading, breadcrumb, tab title and palette
 * agree with the rail. Workspace roots keep the workspace name ("Overview" only makes sense inside
 * the rail). A destination that is a view of a route ("/data/quotes?view=options") matches on its
 * view parameter too.
 */
function resolveNavigationLabel(pathname: string, search: string, workspaceKey: WorkspaceKey): string | null {
  if (pathname === workspacePath(workspaceKey)) return null;
  const view = new URLSearchParams(search).get("view");
  let pathMatch: string | null = null;
  for (const feature of WORKSPACE_NAVIGATION_FEATURES[workspaceKey]) {
    const [featurePath, featureQuery = ""] = feature.route.split("#", 1)[0].split("?", 2);
    if (normalizePathname(featurePath) !== pathname) continue;
    const featureView = new URLSearchParams(featureQuery).get("view");
    if (featureView) {
      if (featureView === view) return feature.label;
    } else if (pathMatch === null) {
      pathMatch = feature.label;
    }
  }
  return pathMatch;
}

function normalizePathname(pathname: string): string {
  return pathname.split(/[?#]/, 1)[0].replace(/\/+$/, "") || "/";
}
