import type { SessionInfo, WorkspaceSummary } from "@/types";
import type { DataProvenanceKind } from "@/app-shell.data-provenance-badge";
import { buildShellSystemStatus } from "@/app-shell.system-status";

export type WorkspaceHeaderBadgeVariant =
  | "default"
  | "outline"
  | "success"
  | "warning"
  | "danger"
  | "paper"
  | "live"
  | "research";

export interface WorkspaceHeaderBadge {
  id: string;
  label: string;
  variant: WorkspaceHeaderBadgeVariant;
  ariaLabel: string;
}

export interface WorkspaceHeaderAction {
  label: string;
  ariaLabel: string;
  title: string;
  disabled: boolean;
  disabledReason: string | null;
  busy: boolean;
}

export interface WorkspaceHeaderMetaItem {
  id: string;
  label: string;
  value: string;
  ariaLabel: string;
}

export interface LiveEnvironmentBanner {
  label: string;
  detail: string;
  ariaLabel: string;
  role: "alert";
  ariaLive: "assertive";
}

export interface WorkspaceHeaderViewModel {
  eyebrow: string;
  title: string;
  description: string;
  badges: WorkspaceHeaderBadge[];
  /** Shown in the About disclosure for every maturity; Preview and Setup also show a badge. */
  maturityNote: string;
  /** Accessible name of the About section in the overflow menu. */
  aboutLabel: string;
  metaItems: WorkspaceHeaderMetaItem[];
  sessionLabel: string;
  sessionRoleLabel: string | null;
  sessionPillAriaLabel: string;
  refreshAction: WorkspaceHeaderAction | null;
  liveAnnouncement: string;
  ariaBusy: boolean;
  isLiveEnvironment: boolean;
  liveBanner: LiveEnvironmentBanner | null;
}

interface BuildWorkspaceHeaderViewModelOptions {
  workspace: WorkspaceSummary;
  session: SessionInfo | null;
  /** The signed-in operator; the session displayName is only the desk label. */
  signedInUsername?: string | null;
  canRefresh: boolean;
  refreshing?: boolean;
  /** The page name that ends the breadcrumb and is the header's heading. Defaults to the workspace. */
  pageTitle?: string;
  dataProvenance?: DataProvenanceKind;
}

export function buildWorkspaceHeaderViewModel({
  workspace,
  session,
  signedInUsername = null,
  canRefresh,
  refreshing = false,
  pageTitle,
  dataProvenance = "unknown"
}: BuildWorkspaceHeaderViewModelOptions): WorkspaceHeaderViewModel {
  // The live rule comes from the shared system-status model: a LIVE session agreeing with verified
  // real data. LIVE with unverified data keeps the masthead's LIVE badge and provenance qualifier.
  const systemStatus = buildShellSystemStatus({ session, sessionLoading: false, dataProvenance });
  const isLiveEnvironment = systemStatus.environment.kind === "live" && !systemStatus.liveWithUnverifiedData;
  const refreshLabel = refreshing ? "Refreshing" : "Refresh";
  const refreshDisabledReason = refreshing
    ? `${workspace.label} workspace data is refreshing.`
    : null;

  return {
    eyebrow: "Workspace",
    // The breadcrumb's last crumb is the heading; the route body carries the task title.
    title: pageTitle ?? workspace.label,
    description: workspace.description,
    // Available maturity is the normal state and lives only in About. Preview and Setup change
    // what an operator can rely on, so they stay visible beside the heading.
    badges: workspace.maturity === "Available"
      ? []
      : [{
          id: "maturity",
          label: workspace.maturity,
          variant: workspace.maturity === "Preview" ? "research" : "warning",
          ariaLabel: `${workspace.label} product maturity: ${workspace.maturity}`
        }],
    maturityNote: `Product maturity: ${workspace.maturity}.`,
    aboutLabel: `About ${workspace.label}`,
    metaItems: [],
    sessionLabel: session?.displayName ?? "Loading session",
    sessionRoleLabel: session?.role ?? null,
    sessionPillAriaLabel: session
      ? signedInUsername?.trim()
        ? `Signed in as ${signedInUsername.trim()}, role ${session.role}, desk ${session.displayName}`
        : `Desk ${session.displayName}, role ${session.role}`
      : "Session context loading",
    refreshAction: canRefresh
      ? {
          label: refreshLabel,
          ariaLabel: refreshing
            ? `Refreshing ${workspace.label} workspace data`
            : `Refresh ${workspace.label} workspace data`,
          title: refreshing
            ? `${workspace.label} workspace data is refreshing`
            : `Refresh ${workspace.label} workspace data`,
          disabled: refreshing,
          disabledReason: refreshDisabledReason,
          busy: refreshing
        }
      : null,
    liveAnnouncement: refreshing ? `Refreshing ${workspace.label} workspace data.` : "",
    ariaBusy: refreshing,
    isLiveEnvironment,
    liveBanner: isLiveEnvironment
      ? {
          label: "LIVE ENVIRONMENT",
          detail: "All orders and position changes are executed against real accounts. Review all actions carefully before confirming.",
          ariaLabel: "Live environment warning: all actions execute against real accounts",
          role: "alert",
          ariaLive: "assertive"
        }
      : null
  };
}
