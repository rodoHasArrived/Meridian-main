import { appendOperatingScopeToRoute, type AppShellOperatingScopeState } from "@/app-shell.operating-scope";
import { appendAccountingNavigationContextToRoute } from "@/lib/accounting-navigation";
import { workspacePath } from "@/lib/workspace";
import {
  DAILY_CONTROL_TOWER_NAVIGATION_LABEL,
  resolveWorkstationDestinationLabel,
  type WorkstationRoutePresentation
} from "@/lib/workstation-route-presentation";
import type { WorkspaceKey } from "@/types";

/** One crumb of the shell breadcrumb. Ancestors carry a route; the current page does not. */
export interface WorkstationBreadcrumb {
  label: string;
  /** In-app route (path plus carried query), or null for the current page. */
  route: string | null;
  current: boolean;
}

export interface BuildWorkstationBreadcrumbsOptions {
  presentation: WorkstationRoutePresentation;
  pathname: string;
  /** The route's search, used to carry Accounting context into Accounting ancestors. */
  search?: string;
  operatingScope?: AppShellOperatingScopeState | null;
}

/**
 * A workspace destination route with the operator's operating scope and, inside Accounting, only
 * the allowlisted Accounting context (fundProfileId, ledgerBookId, periodId, workflowStatus).
 * Route-owned ids such as journalEntryId, approvalId or tab never cross to a parent.
 */
export function buildWorkspaceScopedRoute(
  workspaceKey: WorkspaceKey,
  route: string,
  operatingScope: AppShellOperatingScopeState | null | undefined,
  search: string
): string {
  const scopedRoute = operatingScope ? appendOperatingScopeToRoute(route, operatingScope) : route;
  return workspaceKey === "accounting"
    ? appendAccountingNavigationContextToRoute(scopedRoute, search)
    : scopedRoute;
}

/**
 * Home / Workspace / Parent / Current. Home is the Daily Control Tower ("Today" in the sidebar);
 * it is the only crumb on the Daily Control Tower itself. Parents are listed only when they are
 * sidebar destinations, so every ancestor is a real, implemented route.
 */
export function buildWorkstationBreadcrumbs({
  presentation,
  pathname,
  search = "",
  operatingScope = null
}: BuildWorkstationBreadcrumbsOptions): WorkstationBreadcrumb[] {
  if (presentation.isHome || presentation.workspaceKey === null || presentation.workspaceLabel === null) {
    return [{ label: DAILY_CONTROL_TOWER_NAVIGATION_LABEL, route: null, current: true }];
  }

  const workspaceKey = presentation.workspaceKey;
  const home: WorkstationBreadcrumb = {
    label: DAILY_CONTROL_TOWER_NAVIGATION_LABEL,
    route: operatingScope ? appendOperatingScopeToRoute("/", operatingScope) : "/",
    current: false
  };
  const workspaceIsCurrent = presentation.navigationLabel === presentation.workspaceLabel;
  if (workspaceIsCurrent) {
    return [home, { label: presentation.workspaceLabel, route: null, current: true }];
  }

  const rootPath = workspacePath(workspaceKey);
  const workspaceCrumb: WorkstationBreadcrumb = {
    label: presentation.workspaceLabel,
    route: buildWorkspaceScopedRoute(workspaceKey, rootPath, operatingScope, search),
    current: false
  };
  const parents = presentation.isNotFound
    ? []
    : resolveParentPaths(pathname, rootPath).flatMap((parentPath): WorkstationBreadcrumb[] => {
        const label = resolveWorkstationDestinationLabel(parentPath);
        return label
          ? [{ label, route: buildWorkspaceScopedRoute(workspaceKey, parentPath, operatingScope, search), current: false }]
          : [];
      });

  return [home, workspaceCrumb, ...parents, { label: presentation.navigationLabel, route: null, current: true }];
}

/** Path prefixes strictly between the workspace root and the current page. */
function resolveParentPaths(pathname: string, rootPath: string): string[] {
  const normalized = pathname.split(/[?#]/, 1)[0].replace(/\/+$/, "");
  if (!normalized.startsWith(`${rootPath}/`)) return [];
  const segments = normalized.slice(rootPath.length + 1).split("/").filter(Boolean);
  return segments.slice(0, -1).map((_, index) => `${rootPath}/${segments.slice(0, index + 1).join("/")}`);
}
