import type { WorkspaceKey } from "@/types";
import {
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
      isDetail: false
    };
  }

  const workspace = workspaceForKey(normalizeWorkspacePath(normalizedPath));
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
    isDetail: /\/detail$/.test(normalizedPath) || normalizedPath.startsWith("/records/instrument/")
  };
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
