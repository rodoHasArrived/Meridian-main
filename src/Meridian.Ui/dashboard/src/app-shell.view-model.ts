import type { OperatorTriageItem } from "@/lib/operator-inbox-triage";
import {
  normalizeWorkspacePath,
  workspaceForPath
} from "@/lib/workspace";
import {
  buildCommandPaletteTriggerState,
  type AppShellCommandPaletteTriggerState
} from "@/app-shell.command-palette";
import {
  buildRouteFocusState,
  type AppShellRouteFocusState
} from "@/app-shell.route-focus";
import {
  isWorkstationHomePath,
  resolveWorkstationRoutePresentation,
  type WorkstationRoutePresentation
} from "@/lib/workstation-route-presentation";
import {
  buildShellFailureItems,
  buildShellStatusPanel,
  type AppShellWorkspaceErrorMap,
  type ShellStatusPanel
} from "@/app-shell.status-panel";
import {
  buildTrustStripState,
  type AppShellTrustStripState
} from "@/app-shell.trust-strip";
import {
  buildAppShellAttentionState,
  type AppShellAttentionState
} from "@/app-shell.attention";
import type { DataProvenanceKind } from "@/app-shell.data-provenance-badge";
import { buildWorkflowContinuityViewModel } from "@/app-shell.workflow-continuity-view-model";
import type { AppShellOperatingScopeInput } from "@/app-shell.operating-scope";
import type { AppShellWorkflowContinuityViewModel } from "@/app-shell.workflow-continuity-types";
import type { WorkstationCrossScreenCounts } from "@/types/cross-screen-counts";
import type {
  DataWorkspaceResponse,
  AccountingWorkspaceResponse,
  OperatorWorkflowHomeSummary,
  ReportingWorkspaceResponse,
  PortfolioWorkspaceResponse,
  StrategyWorkspaceResponse,
  SessionInfo,
  SystemOverviewResponse,
  TradingWorkspaceResponse,
  WorkspaceKey,
  WorkspaceSummary
} from "@/types";

export {
  buildCommandPaletteTriggerState,
  COMMAND_PALETTE_DIALOG_ID,
  isAppShellEditableShortcutTarget,
  resolveAppShellCommandPaletteShortcut
} from "@/app-shell.command-palette";
export type {
  AppShellCommandPaletteShortcutCommand,
  AppShellCommandPaletteShortcutState,
  AppShellCommandPaletteTriggerState
} from "@/app-shell.command-palette";
export { buildDevelopmentFixtureNoticeViewModel } from "@/app-shell.development-fixture-notice";
export type { DevelopmentFixtureNoticeStep, DevelopmentFixtureNoticeViewModel } from "@/app-shell.development-fixture-notice";
export { buildDataProvenanceBadgeViewModel, normalizeDataProvenance } from "@/app-shell.data-provenance-badge";
export type { DataProvenanceBadgeViewModel, DataProvenanceKind } from "@/app-shell.data-provenance-badge";
export type { AppShellLinkedContextItem } from "@/app-shell.linked-context";
export type { AppShellRouteFocusState } from "@/app-shell.route-focus";
export type { ShellStatusItem, ShellStatusPanel, ShellStatusTone } from "@/app-shell.status-panel";
export type { AppShellTrustStripItem, AppShellTrustStripState, AppShellTrustStripTone } from "@/app-shell.trust-strip";
export type { AppShellAttentionSignal, AppShellAttentionSignalId, AppShellAttentionState } from "@/app-shell.attention";
export type {
  AppShellDecisionBrief,
  AppShellEvidenceTimelineItem,
  AppShellOperatorFocusItem,
  AppShellPrimaryOperatorWorkflowStep,
  AppShellWorkflowContinuityDisclosurePanel,
  AppShellWorkflowContinuityDisclosurePanelId,
  AppShellWorkflowContinuityDisclosureState,
  AppShellWorkflowContinuityStatusTone,
  AppShellWorkflowContinuityStep,
  AppShellWorkflowContinuityViewModel
} from "@/app-shell.workflow-continuity-types";
export {
  appendOperatingScopeToRoute,
  buildOperatingScopeFromSearch,
  normalizeOperatingContextSymbol,
  readOperatingContextSymbolFromSearch,
  readOperatingScopeFromSearch,
  removeOperatingScopeFromSearch,
  summarizeOperatingScopeForRoute
} from "@/app-shell.operating-scope";
export type {
  AppShellOperatingScopeInput,
  AppShellOperatingScopeItem,
  AppShellOperatingScopeQueryKey,
  AppShellOperatingScopeQueryParam,
  AppShellOperatingScopeState
} from "@/app-shell.operating-scope";

export interface AppShellViewState {
  activeWorkspace: WorkspaceSummary;
  location: AppShellLocation;
  statusPanel: ShellStatusPanel | null;
  canRenderRoutes: boolean;
  routeFocus: AppShellRouteFocusState;
  /** The one route naming the title, announcement, header, breadcrumb and fallbacks read. */
  routePresentation: WorkstationRoutePresentation;
  trustStrip: AppShellTrustStripState;
  /** The single attention state the masthead pill, page status rows, Today and the footer read. */
  attention: AppShellAttentionState;
  workflowContinuity: AppShellWorkflowContinuityViewModel;
  commandPaletteTrigger: AppShellCommandPaletteTriggerState;
}

export type AppShellLocation =
  | { kind: "home" }
  | { kind: "workspace"; workspaceKey: WorkspaceKey };

export interface AppShellWorkspacePayload {
  session: SessionInfo | null;
  overview: SystemOverviewResponse | null;
  crossScreenCounts?: WorkstationCrossScreenCounts | null;
  strategy: StrategyWorkspaceResponse | null;
  trading: TradingWorkspaceResponse | null;
  portfolio: PortfolioWorkspaceResponse | null;
  data: DataWorkspaceResponse | null;
  accounting: AccountingWorkspaceResponse | null;
  reporting: ReportingWorkspaceResponse | null;
  workflowSummary: OperatorWorkflowHomeSummary | null;
}

export type WorkspaceErrorMap = AppShellWorkspaceErrorMap;

export interface BuildAppShellViewStateOptions {
  pathname: string;
  search?: string;
  hash?: string;
  operatingContextSymbol?: string | null;
  operatingContextScope?: AppShellOperatingScopeInput | null;
  commandPaletteOpen?: boolean;
  loading: boolean;
  error: string | null;
  workflowError?: string | null;
  workspaceErrors: WorkspaceErrorMap;
  usingDevelopmentFixtures?: boolean;
  dataProvenance?: DataProvenanceKind;
  payload: AppShellWorkspacePayload;
  /** The shared operator inbox for the attention list, or null while loading or unavailable. */
  inboxItems?: readonly OperatorTriageItem[] | null;
  inboxRead?: "loading" | "available" | "failed";
  /** The signed-in operator, for copy that names the person rather than the session's desk label. */
  signedInUsername?: string | null;
}

export function buildAppShellViewState({
  pathname,
  search = "",
  hash = "",
  operatingContextSymbol = null,
  operatingContextScope = null,
  commandPaletteOpen = false,
  loading,
  error,
  workflowError = null,
  workspaceErrors,
  usingDevelopmentFixtures = false,
  dataProvenance,
  payload,
  inboxRead,
  inboxItems = null,
  signedInUsername = null
}: BuildAppShellViewStateOptions): AppShellViewState {
  const activeWorkspace = getWorkspaceForPath(pathname);
  const location = resolveAppShellLocation(pathname);
  const routePresentation = resolveWorkstationRoutePresentation(pathname, search, hash);
  const failedItems = buildShellFailureItems(workspaceErrors, workflowError);
  const hasAnyPayload = Boolean(
    payload.session
    || payload.overview
    || payload.strategy
    || payload.trading
    || payload.portfolio
    || payload.data
    || payload.accounting
    || payload.reporting
  );
  const bootstrapFailed = !loading && !hasAnyPayload;
  const canRenderRoutes = !bootstrapFailed && (!loading || activeWorkspace.key === "accounting");
  const trustStrip = buildTrustStripState({
    loading,
    bootstrapFailed,
    usingDevelopmentFixtures,
    dataProvenance,
    workspaceErrors,
    session: payload.session,
    signedInUsername,
    data: payload.data,
    crossScreenCounts: payload.crossScreenCounts ?? null
  });
  const workflowContinuity = buildWorkflowContinuityViewModel(
    pathname,
    search,
    hash,
    activeWorkspace,
    {
      loading,
      error,
      workflowError,
      workspaceErrors,
      payload
    },
    operatingContextSymbol,
    operatingContextScope
  );

  return {
    activeWorkspace,
    location,
    statusPanel: buildShellStatusPanel({
      loading,
      error,
      failedItems,
      bootstrapFailed
    }),
    canRenderRoutes,
    routeFocus: buildRouteFocusState(pathname, search, hash, routePresentation),
    routePresentation,
    trustStrip,
    attention: buildAppShellAttentionState({
      loading,
      bootstrapFailed,
      failedItems,
      error,
      trustStrip,
      workflowContinuity,
      degradedMode: payload.overview?.degradedMode ?? null,
      inboxItems,
      inboxRead
    }),
    workflowContinuity,
    commandPaletteTrigger: buildCommandPaletteTriggerState(commandPaletteOpen)
  };
}

export function resolveAppShellLocation(pathname: string): AppShellLocation {
  return isWorkstationHomePath(pathname)
    ? { kind: "home" }
    : { kind: "workspace", workspaceKey: normalizeWorkspacePath(pathname) };
}

export function getWorkspaceForPath(pathname: string): WorkspaceSummary {
  return workspaceForPath(pathname);
}

export function normalizeWorkspace(pathname: string): WorkspaceKey {
  return normalizeWorkspacePath(pathname);
}
