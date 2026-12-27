import {
  appendRouteQuery,
  canonicalizeWorkspaceSummaries,
  normalizeWorkspacePath,
  UNWIRED_WORKSTATION_ROUTES,
  WORKSPACES,
  workflowTargetPath,
  workspacePath
} from "@/lib/workspace";
import { WORKSPACE_NAVIGATION_FEATURES, WORKSTATION_SEARCH_FEATURES } from "@/lib/workstation-features";
import { findTaskFeatureIds } from "@/lib/workstation-task-words";
import { appendAccountingNavigationContextToRoute } from "@/lib/accounting-navigation";
import { decodeViewStateEnvelope, VIEW_STATE_QUERY_KEY } from "@/lib/view-state-envelope";
import {
  appendOperatingScopeToRoute,
  buildOperatingScopeFromSearch,
  summarizeOperatingScopeForRoute,
  type AppShellOperatingScopeInput,
  type AppShellOperatingScopeState
} from "@/app-shell.operating-scope";
import type { CommandPaletteActionItem } from "@/components/meridian/command-palette.actions";
import type {
  WorkflowAction,
  WorkflowDefinition,
  WorkflowLibrary,
  WorkflowPreset,
  WorkflowPresetLibrary,
  WorkspaceKey,
  WorkspaceSummary
} from "@/types";

export type CommandPaletteItemKind = "pinned" | "recent" | "focus" | "action" | "entity" | "workspace" | "route" | "workflow" | "preset";
export type CommandPaletteItemStatusTone = "blocked" | "review" | "ready" | "current" | "neutral";
export type CommandPaletteFocusBoundary = "first" | "last" | "middle" | "outside" | "none";
export type CommandPaletteFocusTarget = "search" | "command" | "other";
export type CommandPaletteKeyCommand =
  | "close"
  | "disarm-action"
  | "activate-first-command"
  | "focus-first"
  | "focus-last"
  | "focus-next-command"
  | "focus-previous-command"
  | null;

export interface CommandPaletteItem {
  id: string;
  kind: CommandPaletteItemKind;
  label: string;
  description: string;
  route: string;
  routeLabel: string;
  statusLabel: string;
  statusTone: CommandPaletteItemStatusTone;
  statusVisible: boolean;
  commandLabel: string;
  ariaLabel: string;
  presetId: string | null;
  /** Search-only aliases; never displayed as the command purpose. */
  keywords?: readonly string[];
  /** Set for runnable action items; the component resolves the handler by item id. */
  action?: { actionId: string; confirm: boolean } | null;
  recordId?: string;
  active: boolean;
}

export interface CommandPaletteGroup {
  kind: CommandPaletteItemKind;
  label: string;
  countLabel: string;
  ariaLabel: string;
  items: CommandPaletteItem[];
}

export interface CommandPaletteEmptyState {
  id: string;
  titleId: string;
  detailId: string;
  actionId: string | null;
  title: string;
  detail: string;
  statusLabel: string;
  actionLabel: string | null;
  actionAriaLabel: string | null;
  canClearSearch: boolean;
}

export interface CommandPaletteWorkflowData {
  workflowLibrary?: WorkflowLibrary | null;
  workflowPresets?: WorkflowPresetLibrary | null;
  workflowError?: string | null;
  operatorFocusItems?: CommandPaletteFocusAction[] | null;
  entityItems?: CommandPaletteEntityItem[] | null;
  actionItems?: CommandPaletteActionItem[] | null;
  entitySearchStatus?: "idle" | "searching" | "ready" | "degraded" | "error" | null;
  entitySearchError?: string | null;
  /** Pages this viewer pinned, then the ones they visited recently, newest first (UX Phase D). */
  pinnedPages?: readonly { route: string; label: string }[] | null;
  recentPages?: readonly { route: string; label: string }[] | null;
}

export interface CommandPaletteFocusAction {
  id: string;
  label: string;
  detail: string;
  route: string;
  workspaceLabel: string;
  actionLabel: string;
  tone: "ready" | "review" | "blocked" | "pending";
  ariaLabel: string;
}

export interface CommandPaletteEntityItem {
  id: string;
  label: string;
  description: string;
  route: string;
  sourceLabel: string;
  recordId?: string;
  commandLabel: string;
  ariaLabel: string;
  statusLabel?: string | null;
}


export interface CommandPaletteViewModel {
  title: string;
  subtitle: string;
  routeSummary: string;
  shortcutHint: string;
  scopeLabel: string;
  operatingContextLabel: string | null;
  backendStatusLabel: string | null;
  commandListLabel: string;
  itemCountLabel: string;
  activeWorkspaceLabel: string;
  initialFocusItemId: string | null;
  items: CommandPaletteItem[];
  query: string;
  searchInputLabel: string;
  searchPlaceholder: string;
  searchDescribedBy: string;
  filteredItems: CommandPaletteItem[];
  commandGroups: CommandPaletteGroup[];
  recommendedItems: CommandPaletteItem[];
  recommendedItemsLabel: string;
  recommendedItemsCountLabel: string;
  filteredItemCountLabel: string;
  emptyState: CommandPaletteEmptyState | null;
  entitySearchStatusLabel: string | null;
}

const COMMAND_KIND_LABELS: Record<CommandPaletteItemKind, string> = {
  pinned: "Pinned pages",
  recent: "Recent pages",
  focus: "Focus actions",
  action: "Actions",
  entity: "Entities",
  workspace: "Workspaces",
  route: "Quick routes",
  preset: "Presets",
  workflow: "Workflows"
};

const COMMAND_KIND_SINGULAR_LABELS: Record<CommandPaletteItemKind, string> = {
  pinned: "pinned page",
  recent: "recent page",
  focus: "focus action",
  action: "action",
  entity: "entity",
  workspace: "workspace",
  route: "quick route",
  preset: "preset",
  workflow: "workflow"
};

const COMMAND_KIND_PLURAL_LABELS: Record<CommandPaletteItemKind, string> = {
  pinned: "pinned pages",
  recent: "recent pages",
  focus: "focus actions",
  action: "actions",
  entity: "entities",
  workspace: "workspaces",
  route: "quick routes",
  preset: "presets",
  workflow: "workflows"
};

const COMMAND_KIND_ORDER: CommandPaletteItemKind[] = ["pinned", "recent", "focus", "action", "entity", "workspace", "route", "preset", "workflow"];
const COMMAND_PALETTE_FILTER_COUNT_ID = "command-palette-filter-count";
const COMMAND_PALETTE_EMPTY_STATE_ID = "command-palette-empty-state";
const COMMAND_PALETTE_EMPTY_STATE_TITLE_ID = "command-palette-empty-state-title";
const COMMAND_PALETTE_EMPTY_STATE_DETAIL_ID = "command-palette-empty-state-detail";
const COMMAND_PALETTE_CLEAR_SEARCH_ID = "command-palette-clear-search";


export interface CommandPaletteKeyboardState {
  key: string;
  shiftKey?: boolean;
  focusBoundary: CommandPaletteFocusBoundary;
  focusTarget?: CommandPaletteFocusTarget;
  /** True while a confirm-required action item is armed awaiting its second activation. */
  actionArmed?: boolean;
}

export function buildCommandPaletteViewModel(
  pathname: string,
  workspaces: WorkspaceSummary[] = WORKSPACES,
  workflowData: CommandPaletteWorkflowData = {},
  query = "",
  operatingContextSymbol: string | null = null,
  operatingContextScope: AppShellOperatingScopeInput | null = null
): CommandPaletteViewModel {
  const activeKey = normalizeWorkspacePath(pathname);
  const activeRouteParts = splitActiveRoute(pathname);
  const visibleWorkspaces = canonicalizeWorkspaceSummaries(workspaces);
  const operatingScope = buildOperatingScopeFromSearch(activeRouteParts.search, {
    ...(operatingContextScope ?? {}),
    symbol: operatingContextScope?.symbol ?? operatingContextSymbol
  });
  const focusItems = buildFocusItems(workflowData.operatorFocusItems ?? [], pathname, operatingScope);
  const actionItems = buildActionItems(workflowData.actionItems ?? []);
  const normalizedQuery = query.trim();
  const entityItems = normalizedQuery ? buildEntityItems(workflowData.entityItems ?? [], pathname) : [];
  const workspaceItems = buildWorkspaceItems(visibleWorkspaces, activeKey, operatingScope, activeRouteParts.search);
  const routeItems = buildRouteItems(pathname, operatingScope);
  const presetItems = buildPresetItems(workflowData.workflowPresets?.presets ?? [], pathname, operatingScope);
  const workflowItems = buildWorkflowItems(workflowData.workflowLibrary?.workflows ?? [], pathname, operatingScope);
  const pinnedItems = buildSavedPageItems("pinned", workflowData.pinnedPages ?? [], pathname);
  const pinnedRoutes = new Set(pinnedItems.map((item) => item.route));
  const recentItems = buildSavedPageItems("recent", (workflowData.recentPages ?? []).filter((page) => !pinnedRoutes.has(page.route)), pathname)
    .filter((item) => !item.active);
  const items = [...pinnedItems, ...recentItems, ...focusItems, ...actionItems, ...entityItems, ...workspaceItems, ...routeItems, ...presetItems, ...workflowItems];
  const filteredItems = filterCommandItems(items, normalizedQuery);
  const commandGroups = buildCommandPaletteGroups(filteredItems);
  const hasWorkflowBackend = Boolean(
    workflowData.workflowLibrary || workflowData.workflowPresets || workflowData.workflowError
  );
  const emptyState = buildCommandPaletteEmptyState(
    items.length,
    filteredItems.length,
    normalizedQuery,
    hasWorkflowBackend,
    workflowData.entitySearchStatus === "error" || workflowData.entitySearchStatus === "degraded"
      ? workflowData.entitySearchError
      : null
  );

  const activeWorkspace = workspaceItems.find((item) => item.active);
  const activeRoute = routeItems.filter((item) => item.active).sort(compareActiveRouteSpecificity)[0];
  const activeWorkspaceLabel = activeWorkspace ? `Current: ${activeWorkspace.label}` : "No active workspace";
  const recommendedItems = buildRecommendedCommandItems(items, activeRoute?.id ?? null, activeWorkspace?.id ?? null);

  return {
    title: hasWorkflowBackend ? "Open workflow command" : "Open workstation command",
    subtitle: focusItems.length > 0
      ? "Jump to ranked operator focus, shared workflows, presets, quick routes, and canonical workspaces."
      : hasWorkflowBackend
      ? "Route through shared workflows, presets, quick routes, and canonical workspaces."
      : "Route to common operator workflows and canonical workspaces.",
    routeSummary: buildRouteSummary(
      activeWorkspaceLabel,
      Boolean(activeWorkspace),
      hasWorkflowBackend,
      workflowData.workflowError,
      focusItems.length
    ),
    shortcutHint: "Esc to close",
    scopeLabel: hasWorkflowBackend ? "Shared workflow, route, and workspace routing" : "Canonical workspace and route routing",
    operatingContextLabel: operatingScope.hasScope ? operatingScope.summary : null,
    backendStatusLabel: buildBackendStatusLabel(hasWorkflowBackend, workflowItems.length, presetItems.length, workflowData.workflowError),
    entitySearchStatusLabel: buildEntitySearchStatusLabel(
      normalizedQuery,
      entityItems.length,
      workflowData.entitySearchStatus ?? "idle",
      workflowData.entitySearchError ?? null
    ),
    commandListLabel: hasWorkflowBackend
      ? `${items.length} command${items.length === 1 ? "" : "s"}`
      : `${items.length} workstation command${items.length === 1 ? "" : "s"}`,
    itemCountLabel: hasWorkflowBackend
      ? buildItemCountLabel(
          workspaceItems.length,
          routeItems.length,
          presetItems.length,
          workflowItems.length,
          focusItems.length,
          entityItems.length,
          actionItems.length
        )
      : buildLocalItemCountLabel(workspaceItems.length, routeItems.length, focusItems.length, entityItems.length, actionItems.length),
    activeWorkspaceLabel,
    initialFocusItemId:
      filteredItems.find((item) => item.kind === "focus")?.id
      ?? filteredItems.find((item) => item.id === activeRoute?.id)?.id
      ?? filteredItems.find((item) => item.id === activeWorkspace?.id)?.id
      ?? filteredItems[0]?.id
      ?? null,
    items,
    query,
    searchInputLabel: "Search command palette",
    searchPlaceholder: "Go to route, action, or record...",
    searchDescribedBy: emptyState
      ? `${COMMAND_PALETTE_FILTER_COUNT_ID} ${emptyState.detailId}`
      : COMMAND_PALETTE_FILTER_COUNT_ID,
    filteredItems,
    commandGroups,
    recommendedItems,
    recommendedItemsLabel: "Recommended commands",
    recommendedItemsCountLabel: `${recommendedItems.length} recommended command${recommendedItems.length === 1 ? "" : "s"}`,
    filteredItemCountLabel: buildFilteredItemCountLabel(filteredItems.length, items.length, normalizedQuery),
    emptyState
  };
}

function buildRecommendedCommandItems(
  items: CommandPaletteItem[],
  activeRouteId: string | null,
  activeWorkspaceId: string | null
): CommandPaletteItem[] {
  const recommendedIds = [
    ...items.filter((item) => item.kind === "focus").map((item) => item.id),
    activeRouteId,
    activeWorkspaceId,
    ...items
      .filter((item) => item.kind === "route" && /evidence|readiness|reconciliation|provider|report/i.test(`${item.label} ${item.description}`))
      .map((item) => item.id),
    ...items.filter((item) => item.kind === "preset").map((item) => item.id)
  ].filter((id): id is string => Boolean(id));

  const seen = new Set<string>();
  const recommendedItems: CommandPaletteItem[] = [];

  for (const id of recommendedIds) {
    if (seen.has(id)) continue;
    const item = items.find((candidate) => candidate.id === id);
    if (!item) continue;

    seen.add(id);
    recommendedItems.push(item);

    if (recommendedItems.length >= 4) break;
  }

  return recommendedItems;
}

function buildCommandPaletteEmptyState(
  totalCount: number,
  filteredCount: number,
  normalizedQuery: string,
  hasWorkflowBackend: boolean,
  entitySearchError: string | null = null
): CommandPaletteEmptyState | null {
  if (totalCount === 0) {
    return {
      id: COMMAND_PALETTE_EMPTY_STATE_ID,
      titleId: COMMAND_PALETTE_EMPTY_STATE_TITLE_ID,
      detailId: COMMAND_PALETTE_EMPTY_STATE_DETAIL_ID,
      actionId: null,
      title: hasWorkflowBackend ? "No workflow commands available" : "No workstation commands available",
      detail: hasWorkflowBackend
        ? "Workflow and workspace data did not load; retry workspace data before navigating."
        : "Workspace data did not load; retry workspace data before navigating.",
      statusLabel: "Unavailable",
      actionLabel: null,
      actionAriaLabel: null,
      canClearSearch: false
    };
  }

  if (normalizedQuery && filteredCount === 0) {
    return {
      id: COMMAND_PALETTE_EMPTY_STATE_ID,
      titleId: COMMAND_PALETTE_EMPTY_STATE_TITLE_ID,
      detailId: COMMAND_PALETTE_EMPTY_STATE_DETAIL_ID,
      actionId: COMMAND_PALETTE_CLEAR_SEARCH_ID,
      title: "No matching commands",
      detail: entitySearchError
        ? `No commands match "${normalizedQuery}". Entity search is unavailable; local workstation commands remain available. Clear the search to return to all workstation commands.`
        : `No commands match "${normalizedQuery}". Clear the search to return to all workstation commands.`,
      statusLabel: "Empty",
      actionLabel: "Clear search",
      actionAriaLabel: `Clear command palette search for ${normalizedQuery}`,
      canClearSearch: true
    };
  }

  return null;
}

function buildEntitySearchStatusLabel(
  normalizedQuery: string,
  entityCount: number,
  status: NonNullable<CommandPaletteWorkflowData["entitySearchStatus"]>,
  error: string | null
) {
  if (!normalizedQuery) {
    return null;
  }

  if (status === "searching") {
    return "Searching entities";
  }

  if (status === "degraded") {
    return error ? `Entity search degraded: ${error}` : "Entity search degraded";
  }

  if (status === "error") {
    return error ? `Entity search unavailable: ${error}` : "Entity search unavailable";
  }

  if (entityCount > 0) {
    return `${entityCount} entity result${entityCount === 1 ? "" : "s"}`;
  }

  return null;
}

export function buildCommandPaletteGroups(items: CommandPaletteItem[]): CommandPaletteGroup[] {
  const order = items.some((item) => item.recordId)
    ? ["entity" as const, ...COMMAND_KIND_ORDER.filter((kind) => kind !== "entity")]
    : COMMAND_KIND_ORDER;
  return order
    .map((kind) => {
      const groupItems = items.filter((item) => item.kind === kind);
      const label = COMMAND_KIND_LABELS[kind];
      const singularLabel = COMMAND_KIND_SINGULAR_LABELS[kind];
      const countLabel = `${groupItems.length} ${groupItems.length === 1 ? singularLabel : COMMAND_KIND_PLURAL_LABELS[kind]}`;

      return {
        kind,
        label,
        countLabel,
        ariaLabel: `${label}: ${countLabel}`,
        items: groupItems
      };
    })
    .filter((group) => group.items.length > 0);
}

export function resolveCommandPaletteKeyCommand({
  key,
  shiftKey = false,
  focusBoundary,
  focusTarget = "other",
  actionArmed = false
}: CommandPaletteKeyboardState): CommandPaletteKeyCommand {
  if (key === "Escape") {
    return actionArmed ? "disarm-action" : "close";
  }

  if (key === "Enter" && focusTarget === "search") {
    return "activate-first-command";
  }

  if (key === "ArrowDown") {
    return "focus-next-command";
  }

  if (key === "ArrowUp") {
    return "focus-previous-command";
  }

  if (key !== "Tab") {
    return null;
  }

  if (focusBoundary === "none") {
    return null;
  }

  if (shiftKey && (focusBoundary === "first" || focusBoundary === "outside")) {
    return "focus-last";
  }

  if (!shiftKey && (focusBoundary === "last" || focusBoundary === "outside")) {
    return "focus-first";
  }

  return null;
}

function buildWorkspaceItems(
  workspaces: WorkspaceSummary[],
  activeKey: WorkspaceKey,
  operatingScope: AppShellOperatingScopeState,
  navigationSearch: string
): CommandPaletteItem[] {
  return workspaces.map<CommandPaletteItem>((workspace) => {
    const active = workspace.key === activeKey;
    const route = materializeCommandRoute(workspacePath(workspace.key), operatingScope, navigationSearch);
    const rootFeature = WORKSPACE_NAVIGATION_FEATURES[workspace.key]
      .find((entry) => entry.route === workspacePath(workspace.key));

    return {
      id: workspace.key,
      kind: "workspace",
      label: workspace.label,
      description: workspace.description,
      keywords: rootFeature ? [rootFeature.label, ...rootFeature.keywords] : [],
      route,
      routeLabel: route,
      statusLabel: active ? "Current" : workspace.maturity,
      statusTone: active ? "current" : "neutral",
      statusVisible: active,
      commandLabel: active ? `Stay in ${workspace.label}` : `Open ${workspace.label}`,
      ariaLabel: active ? `${workspace.label}, current workspace` : `Open ${workspace.label} workspace`,
      presetId: null,
      active
    };
  });
}

function buildSavedPageItems(
  kind: "pinned" | "recent",
  pages: readonly { route: string; label: string }[],
  pathname: string
): CommandPaletteItem[] {
  return pages.map<CommandPaletteItem>((page) => {
    const active = page.route === pathname;
    return {
      id: `${kind}:${page.route}`,
      kind,
      label: page.label,
      description: kind === "pinned" ? "Pinned page" : "Recently visited page",
      route: page.route,
      routeLabel: page.route.split(/[?#]/)[0] ?? page.route,
      statusLabel: active ? "Current page" : kind === "pinned" ? "Pinned" : "Recent",
      statusTone: active ? "current" : "neutral",
      statusVisible: active,
      commandLabel: `Open ${page.label}`,
      ariaLabel: `${active ? "Current page" : "Open"} ${page.label}, ${kind === "pinned" ? "pinned" : "recently visited"}`,
      presetId: null,
      action: null,
      active
    };
  });
}

function buildActionItems(actions: CommandPaletteActionItem[]): CommandPaletteItem[] {
  return actions.map<CommandPaletteItem>((action) => ({
    id: `action:${action.id}`,
    kind: "action",
    label: action.verbLabel,
    description: [action.description, ...(action.keywords ?? [])].join(" ").trim(),
    route: "",
    routeLabel: "Action",
    statusLabel: action.disabled ? action.disabledReason ?? "Unavailable" : action.confirm ? "Confirm to run" : "Runs now",
    statusTone: action.disabled ? "blocked" : "ready",
    statusVisible: Boolean(action.disabled || action.confirm),
    commandLabel: action.verbLabel,
    ariaLabel: action.disabled
      ? `${action.verbLabel}. Unavailable: ${action.disabledReason ?? "not available right now"}`
      : `${action.verbLabel}. ${action.description}`,
    presetId: null,
    action: { actionId: action.id, confirm: Boolean(action.confirm) },
    active: false
  }));
}

function buildFocusItems(
  actions: CommandPaletteFocusAction[],
  pathname: string,
  operatingScope: AppShellOperatingScopeState
): CommandPaletteItem[] {
  return actions.map<CommandPaletteItem>((action) => {
    const route = materializeCommandRoute(action.route, operatingScope);
    const active = isActiveRoute(pathname, route);
    const carriedScopeSummary = summarizeOperatingScopeForRoute(action.route, operatingScope);
    const description = carriedScopeSummary && route !== action.route
      ? `${action.workspaceLabel}: ${action.detail} ${carriedScopeSummary}.`
      : `${action.workspaceLabel}: ${action.detail}`;
    const tone = commandStatusToneFromFocus(action.tone);
    const statusLabel = active
      ? `Current ${formatFocusTone(action.tone).toLowerCase()}`
      : formatFocusTone(action.tone);

    return {
      id: `focus:${action.id}`,
      kind: "focus",
      label: action.label,
      description,
      route,
      routeLabel: route,
      statusLabel,
      statusTone: tone,
      statusVisible: true,
      commandLabel: action.actionLabel || `Open ${action.label}`,
      ariaLabel: action.ariaLabel || `${action.workspaceLabel}: ${action.label}. ${action.detail}`,
      presetId: null,
      active
    };
  });
}

function buildEntityItems(
  entities: CommandPaletteEntityItem[],
  pathname: string
): CommandPaletteItem[] {
  return entities.map<CommandPaletteItem>((entity) => {
    const active = isActiveRoute(pathname, entity.route);
    return {
      id: `entity:${entity.id}`,
      kind: "entity",
      label: entity.label,
      description: entity.description,
      route: entity.route,
      routeLabel: entity.recordId ? entity.sourceLabel : entity.route,
      recordId: entity.recordId,
      statusLabel: active && !entity.recordId ? "Current" : entity.statusLabel ?? entity.sourceLabel,
      statusTone: active ? "current" : "neutral",
      statusVisible: true,
      commandLabel: entity.commandLabel,
      ariaLabel: entity.ariaLabel,
      presetId: null,
      active
    };
  });
}

function commandStatusToneFromFocus(tone: CommandPaletteFocusAction["tone"]): CommandPaletteItemStatusTone {
  switch (tone) {
    case "blocked":
      return "blocked";
    case "review":
      return "review";
    case "ready":
      return "ready";
    case "pending":
      return "neutral";
  }
}

function formatFocusTone(tone: CommandPaletteFocusAction["tone"]) {
  switch (tone) {
    case "blocked":
      return "Blocked";
    case "review":
      return "Review";
    case "ready":
      return "Ready";
    case "pending":
      return "Pending";
  }
}

function buildRouteItems(pathname: string, operatingScope: AppShellOperatingScopeState): CommandPaletteItem[] {
  const navigationSearch = splitActiveRoute(pathname).search;
  return WORKSTATION_SEARCH_FEATURES.filter(
    (routeCommand) => !UNWIRED_WORKSTATION_ROUTES.has(routeCommand.route)
  ).map<CommandPaletteItem>((routeCommand) => {
    const route = materializeCommandRoute(routeCommand.route, operatingScope, navigationSearch);
    const carriedScopeSummary = summarizeOperatingScopeForRoute(routeCommand.route, operatingScope);
    const description = carriedScopeSummary && route !== routeCommand.route
      ? `${routeCommand.description} ${carriedScopeSummary}.`
      : routeCommand.description;
    const active = isActiveRoute(pathname, route);
    const label = routeCommand.paletteLabel ?? routeCommand.label;
    return {
      id: `route:${routeCommand.id}`,
      kind: "route",
      label,
      description,
      keywords: [routeCommand.label, ...routeCommand.keywords],
      route,
      routeLabel: route,
      statusLabel: active ? "Current" : "Route",
      statusTone: active ? "current" : "neutral",
      statusVisible: active,
      commandLabel: active ? `Stay on ${label}` : `Open ${label}`,
      ariaLabel: active ? `${label}, current route` : `Open ${label} route`,
      presetId: null,
      active
    };
  });
}

function buildPresetItems(
  presets: WorkflowPreset[],
  pathname: string,
  operatingScope: AppShellOperatingScopeState
): CommandPaletteItem[] {
  return [...presets]
    .sort(comparePresets)
    .map<CommandPaletteItem>((preset) => {
      const baseRoute = materializeCommandRoute(workflowTargetPath(preset.targetPageTag, preset.workspaceId), operatingScope);
      const route = appendPresetViewState(baseRoute, preset.viewStateEnvelope ?? null);
      const current = isExactActivePath(pathname, route);

      return {
        id: `preset:${preset.presetId}`,
        kind: "preset",
        label: preset.name,
        description: preset.description?.trim() || `${preset.workflowTitle}: ${preset.actionLabel}`,
        route,
        routeLabel: route,
        statusLabel: current ? "Current" : preset.isPinned ? "Pinned" : "Preset",
        statusTone: current ? "current" : preset.isPinned ? "ready" : "neutral",
        statusVisible: current,
        commandLabel: `Open preset ${preset.name}`,
        ariaLabel: `Open workflow preset ${preset.name}`,
        presetId: preset.presetId,
        active: false
      };
    });
}

function appendPresetViewState(route: string, viewStateEnvelope: string | null): string {
  if (!viewStateEnvelope || !decodeViewStateEnvelope(viewStateEnvelope)) {
    return route;
  }

  return appendRouteQuery(route, { [VIEW_STATE_QUERY_KEY]: viewStateEnvelope });
}

function buildWorkflowItems(
  workflows: WorkflowDefinition[],
  pathname: string,
  operatingScope: AppShellOperatingScopeState
): CommandPaletteItem[] {
  return workflows.flatMap((workflow) =>
    workflow.actions.map<CommandPaletteItem>((action) => buildWorkflowItem(workflow, action, pathname, operatingScope))
  );
}

function buildWorkflowItem(
  workflow: WorkflowDefinition,
  action: WorkflowAction,
  pathname: string,
  operatingScope: AppShellOperatingScopeState
): CommandPaletteItem {
  const route = materializeCommandRoute(
    workflowTargetPath(action.targetPageTag || workflow.entryPageTag, workflow.workspaceId),
    operatingScope
  );
  const current = isExactActivePath(pathname, route);
  const status = workflowActionStatus(action.tone);

  return {
    id: `workflow:${workflow.workflowId}:${action.actionId}`,
    kind: "workflow",
    label: action.label,
    description: `${workflow.title}: ${action.detail || workflow.summary}`,
    route,
    routeLabel: route,
    statusLabel: current ? "Current" : status.label,
    statusTone: current ? "current" : status.tone,
    statusVisible: current || status.visible,
    commandLabel: action.label,
    ariaLabel: `${action.label}, ${workflow.title}`,
    presetId: null,
    active: false
  };
}

function workflowActionStatus(tone: string): {
  label: string;
  tone: CommandPaletteItemStatusTone;
  visible: boolean;
} {
  switch (tone.trim().toLowerCase()) {
    case "critical":
    case "danger":
    case "blocked":
      return { label: "Blocked", tone: "blocked", visible: true };
    case "warning":
    case "review":
    case "reviewrequired":
      return { label: "Review", tone: "review", visible: true };
    case "primary":
    case "success":
    case "ready":
      return { label: "Ready", tone: "ready", visible: true };
    default:
      return { label: "Workflow", tone: "neutral", visible: false };
  }
}

function buildRouteSummary(
  activeWorkspaceLabel: string,
  hasActiveWorkspace: boolean,
  hasWorkflowBackend: boolean,
  workflowError?: string | null,
  focusCount = 0
) {
  const current = hasActiveWorkspace ? activeWorkspaceLabel : "No active workspace";
  const focus = focusCount > 0
    ? ` ${focusCount} ranked focus action${focusCount === 1 ? "" : "s"} available.`
    : "";
  if (!hasWorkflowBackend) {
    return `Route to common operator workflows and canonical workspaces. ${current}.${focus}`;
  }

  if (workflowError) {
    return `Route through shared workflow commands. ${current}.${focus} Workflow library unavailable; local route commands remain available.`;
  }

  return `Route through shared workflow commands. ${current}.${focus}`;
}

function buildBackendStatusLabel(
  hasWorkflowBackend: boolean,
  workflowActionCount: number,
  presetCount: number,
  workflowError?: string | null
) {
  if (!hasWorkflowBackend) {
    return null;
  }

  if (workflowError) {
    return "Workflow library unavailable";
  }

  return `${workflowActionCount} workflow action${workflowActionCount === 1 ? "" : "s"} - ${presetCount} preset${presetCount === 1 ? "" : "s"}`;
}

function buildLocalItemCountLabel(workspaceCount: number, routeCount: number, focusCount = 0, entityCount = 0, actionCount = 0) {
  return joinCommandPaletteCounts([
    focusCount > 0 ? `${focusCount} focus action${focusCount === 1 ? "" : "s"}` : null,
    actionCount > 0 ? `${actionCount} action${actionCount === 1 ? "" : "s"}` : null,
    entityCount > 0 ? `${entityCount} entity result${entityCount === 1 ? "" : "s"}` : null,
    `${workspaceCount} workspace${workspaceCount === 1 ? "" : "s"}`,
    `${routeCount} quick route${routeCount === 1 ? "" : "s"}`
  ]);
}

function buildItemCountLabel(
  workspaceCount: number,
  routeCount: number,
  presetCount: number,
  workflowActionCount: number,
  focusCount = 0,
  entityCount = 0,
  actionCount = 0
) {
  return joinCommandPaletteCounts([
    focusCount > 0 ? `${focusCount} focus action${focusCount === 1 ? "" : "s"}` : null,
    actionCount > 0 ? `${actionCount} action${actionCount === 1 ? "" : "s"}` : null,
    entityCount > 0 ? `${entityCount} entity result${entityCount === 1 ? "" : "s"}` : null,
    `${workspaceCount} workspace${workspaceCount === 1 ? "" : "s"}`,
    `${routeCount} quick route${routeCount === 1 ? "" : "s"}`,
    `${presetCount} preset${presetCount === 1 ? "" : "s"}`,
    `${workflowActionCount} workflow action${workflowActionCount === 1 ? "" : "s"}`
  ]);
}

function joinCommandPaletteCounts(parts: Array<string | null>) {
  return parts.filter((part): part is string => Boolean(part)).join(" - ");
}

function buildFilteredItemCountLabel(filteredCount: number, totalCount: number, query: string) {
  if (!query) {
    return `${totalCount} command${totalCount === 1 ? "" : "s"} available`;
  }

  return `${filteredCount} of ${totalCount} command${totalCount === 1 ? "" : "s"} match`;
}

function filterCommandItems(items: CommandPaletteItem[], query: string) {
  if (!query) {
    return items;
  }

  const terms = query.toLowerCase().split(/\s+/).filter(Boolean);
  if (terms.length === 0) {
    return items;
  }

  const matches = items.filter((item) => {
    if (item.recordId) {
      return true;
    }

    const haystack = [
      item.kind,
      item.label,
      item.commandLabel,
      item.description,
      item.route,
      item.routeLabel,
      item.statusLabel,
      item.ariaLabel,
      ...(item.keywords ?? [])
    ].join(" ").toLowerCase();

    return terms.every((term) => haystack.includes(term));
  });

  // A question in everyday words adds the pages that answer it after every direct match.
  const answers = findTaskFeatureIds(query)
    .map((featureId) => items.find((item) => item.id === `route:${featureId}`))
    .filter((item): item is CommandPaletteItem => item !== undefined && !matches.includes(item));
  return [...matches, ...answers];
}

function isExactActivePath(pathname: string, route: string) {
  const current = splitActiveRoute(pathname);
  const candidate = splitActiveRoute(route);
  return current.pathname === candidate.pathname
    && routeSearchMatches(current, candidate)
    && routeHashMatches(current, candidate);
}

function compareActiveRouteSpecificity(left: CommandPaletteItem, right: CommandPaletteItem): number {
  const leftRoute = splitActiveRoute(left.route);
  const rightRoute = splitActiveRoute(right.route);
  return rightRoute.pathname.length - leftRoute.pathname.length
    || new URLSearchParams(rightRoute.search).size - new URLSearchParams(leftRoute.search).size
    || Number(Boolean(rightRoute.hash)) - Number(Boolean(leftRoute.hash));
}

function isActiveRoute(pathname: string, route: string) {
  const current = splitActiveRoute(pathname);
  const candidate = splitActiveRoute(route);
  const pathMatches = candidate.hash
    ? current.pathname === candidate.pathname
    : current.pathname === candidate.pathname || current.pathname.startsWith(`${candidate.pathname}/`);

  return pathMatches
    && routeSearchMatches(current, candidate)
    && routeHashMatches(current, candidate);
}

function splitActiveRoute(route: string) {
  const hashIndex = route.indexOf("#");
  const routeWithoutHash = hashIndex >= 0 ? route.slice(0, hashIndex) : route;
  const hash = hashIndex >= 0 ? route.slice(hashIndex) : "";
  const searchIndex = routeWithoutHash.indexOf("?");
  const pathname = searchIndex >= 0 ? routeWithoutHash.slice(0, searchIndex) : routeWithoutHash;
  const search = searchIndex >= 0 ? routeWithoutHash.slice(searchIndex) : "";

  return {
    pathname: pathname.replace(/\/+$/, "") || "/",
    search,
    hash
  };
}

function materializeCommandRoute(
  route: string,
  operatingScope: AppShellOperatingScopeState,
  navigationSearch = ""
) {
  const scopedRoute = appendOperatingScopeToRoute(route, operatingScope);
  const pathname = splitActiveRoute(scopedRoute).pathname;
  return pathname === "/accounting" || pathname.startsWith("/accounting/")
    ? appendAccountingNavigationContextToRoute(scopedRoute, navigationSearch)
    : scopedRoute;
}

function routeSearchMatches(
  current: ReturnType<typeof splitActiveRoute>,
  candidate: ReturnType<typeof splitActiveRoute>
) {
  return !candidate.search || current.search === candidate.search;
}

function routeHashMatches(
  current: ReturnType<typeof splitActiveRoute>,
  candidate: ReturnType<typeof splitActiveRoute>
) {
  return !candidate.hash || current.hash === candidate.hash;
}

function comparePresets(left: WorkflowPreset, right: WorkflowPreset) {
  if (left.isPinned !== right.isPinned) {
    return left.isPinned ? -1 : 1;
  }

  const leftUsed = left.lastUsedAt ?? left.updatedAt;
  const rightUsed = right.lastUsedAt ?? right.updatedAt;
  const usageComparison = rightUsed.localeCompare(leftUsed);
  return usageComparison !== 0 ? usageComparison : left.name.localeCompare(right.name);
}
