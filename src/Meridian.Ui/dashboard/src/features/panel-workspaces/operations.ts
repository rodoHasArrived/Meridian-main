// Pure edits to a panel workspace. Each returns a new document, or the same one when nothing changes.
//
// Selections only ever reach the emitting panel's own group. An independent panel tells no one.
// Nothing here writes to the workspace scope or the workstation's global scope on a panel's behalf.
import { CONTEXT_DIMENSION_IDS, capabilityUses, findCapability, findTemplate, type WorkspaceTemplate } from "./catalog";
import {
  MAX_WORKSPACE_GROUPS,
  MAX_WORKSPACE_PANELS,
  MAX_LAYOUT_DEPTH,
  PANEL_WORKSPACE_SCHEMA_VERSION,
  nextTabsId,
  normalizeSizes,
  tabIdsOf
} from "./document";
import type {
  ContextDimension,
  ContextScope,
  ContextValues,
  FloatingWindow,
  LayoutNode,
  PanelInstance,
  PanelWorkspaceDocument,
  SplitNode,
  TabsNode
} from "./model";

export type ContextTarget = { kind: "workspace" } | { kind: "group"; groupId: string } | { kind: "panel"; panelId: string };
export type Edge = "left" | "right" | "top" | "bottom";

const GROUP_NAMES = ["Group A", "Group B", "Group C", "Group D", "Group E", "Group F"];

export function createWorkspace(input: {
  workspaceId: string;
  name: string;
  template?: WorkspaceTemplate | null;
  context?: ContextValues;
}): PanelWorkspaceDocument {
  const template = input.template ? structuredClone(input.template) : null;
  return {
    schemaVersion: PANEL_WORKSPACE_SCHEMA_VERSION,
    workspaceId: input.workspaceId,
    name: input.name,
    description: template?.description ?? null,
    templateId: template?.id ?? null,
    context: input.context ?? {},
    groups: template?.groups ?? [{ id: "group-a", name: GROUP_NAMES[0], context: {} }],
    panels: template?.panels.map((panel) => ({ ...panel, groupId: panel.groupId ?? null })) ?? [],
    layout: template?.layout ?? null,
    maximizedPanelId: null,
    inspectorCollapsed: false
  };
}

/** Puts back the template's panels, arrangement and groups. The workspace's own context is kept. */
export function resetToTemplate(document: PanelWorkspaceDocument): PanelWorkspaceDocument {
  const template = findTemplate(document.templateId);
  if (!template) return document;
  const fresh = createWorkspace({ workspaceId: document.workspaceId, name: document.name, template });
  return {
    ...fresh,
    description: document.description,
    context: document.context,
    ...(document.unresolved ? { unresolved: document.unresolved } : {}),
    groups: fresh.groups.map((group) => {
      const current = document.groups.find((entry) => entry.id === group.id);
      return current ? { ...group, context: current.context, ...(current.unresolved ? { unresolved: current.unresolved } : {}) } : group;
    })
  };
}

// --- Panels ---------------------------------------------------------------------

export function addPanel(
  document: PanelWorkspaceDocument,
  type: string,
  options: { groupId?: string | null; besidePanelId?: string | null } = {}
): { document: PanelWorkspaceDocument; panelId: string | null } {
  if (!findCapability(type) || document.panels.length >= MAX_WORKSPACE_PANELS) return { document, panelId: null };
  let index = 1;
  while (document.panels.some((panel) => panel.id === `${type}-${index}`)) index += 1;
  const panelId = `${type}-${index}`;
  const groupId = options.groupId === undefined ? document.groups[0]?.id ?? null : options.groupId;
  const panel: PanelInstance = { id: panelId, type, groupId, overrides: {} };
  const neighbour = options.besidePanelId ? findTabsOf(document.layout, options.besidePanelId) : firstTabs(document.layout);
  const layout: LayoutNode = document.layout && neighbour
    ? mapTabs(document.layout, neighbour.id, (tabs) => ({ ...withoutCollapse(tabs), panelIds: [...tabs.panelIds, panelId], activePanelId: panelId }))
    : { type: "tabs", id: "tabs-1", panelIds: [panelId], activePanelId: panelId };
  return { document: { ...document, panels: [...document.panels, panel], layout, maximizedPanelId: null }, panelId };
}

export function removePanel(document: PanelWorkspaceDocument, panelId: string): PanelWorkspaceDocument {
  if (!document.panels.some((panel) => panel.id === panelId)) return document;
  const { windows, ...rest } = document;
  const keptWindows = withoutWindow(windows ?? [], panelId);
  return {
    ...rest,
    panels: document.panels.filter((panel) => panel.id !== panelId),
    layout: document.layout ? detach(document.layout, panelId) : null,
    ...(keptWindows.length ? { windows: keptWindows } : {}),
    maximizedPanelId: document.maximizedPanelId === panelId ? null : document.maximizedPanelId
  };
}

// --- Arrangement ------------------------------------------------------------------

export function activatePanel(document: PanelWorkspaceDocument, panelId: string): PanelWorkspaceDocument {
  const tabs = findTabsOf(document.layout, panelId);
  if (!tabs || !document.layout) return document;
  const maximizedPanelId = document.maximizedPanelId ? panelId : null;
  if (tabs.activePanelId === panelId && !tabs.collapsed && maximizedPanelId === document.maximizedPanelId) return document;
  return {
    ...document,
    maximizedPanelId,
    layout: mapTabs(document.layout, tabs.id, (node) => ({ ...withoutCollapse(node), activePanelId: panelId }))
  };
}

/** Adds the panel to another tab group, or reorders it inside its own. */
export function movePanelToTabs(document: PanelWorkspaceDocument, panelId: string, tabsId: string, index?: number): PanelWorkspaceDocument {
  const target = listTabs(document.layout).find((tabs) => tabs.id === tabsId);
  const source = findTabsOf(document.layout, panelId);
  if (!document.layout || !target || !source) return document;
  const rest = target.panelIds.filter((id) => id !== panelId);
  const position = Math.max(0, Math.min(index ?? rest.length, rest.length));
  const panelIds = [...rest.slice(0, position), panelId, ...rest.slice(position)];
  if (source.id === tabsId && panelIds.every((id, order) => id === target.panelIds[order])) return document;
  const base = source.id === tabsId ? document.layout : detach(document.layout, panelId);
  if (!base) return document;
  return { ...document, layout: mapTabs(base, tabsId, (node) => ({ ...withoutCollapse(node), panelIds, activePanelId: panelId })) };
}

/** Splits a tab group and puts the panel on the chosen side of it. */
export function splitPanel(document: PanelWorkspaceDocument, panelId: string, tabsId: string, edge: Edge): PanelWorkspaceDocument {
  const source = findTabsOf(document.layout, panelId);
  if (!document.layout || !source || (source.id === tabsId && source.panelIds.length < 2)) return document;
  const base = detach(document.layout, panelId);
  if (!base || !listTabs(base).some((tabs) => tabs.id === tabsId)) return document;
  const orientation: SplitNode["orientation"] = edge === "left" || edge === "right" ? "row" : "column";
  const before = edge === "left" || edge === "top";
  const added: TabsNode = {
    type: "tabs",
    id: nextTabsId(new Set([document.layout, ...(document.windows ?? []).map((window) => window.layout)].flatMap(tabIdsOf))),
    panelIds: [panelId],
    activePanelId: panelId
  };

  const insert = (node: LayoutNode): LayoutNode => {
    if (node.type === "tabs") {
      if (node.id !== tabsId) return node;
      const target = withoutCollapse(node);
      return { type: "split", orientation, sizes: [0.5, 0.5], children: before ? [added, target] : [target, added] };
    }
    const index = node.children.findIndex((child) => child.type === "tabs" && child.id === tabsId);
    if (index >= 0 && node.orientation === orientation) {
      // Same direction: share the target's space instead of nesting another split.
      const half = node.sizes[index] / 2;
      const children = [...node.children];
      const sizes = [...node.sizes];
      const target = withoutCollapse(children[index] as TabsNode);
      children.splice(index, 1, ...(before ? [added, target] : [target, added]));
      sizes.splice(index, 1, half, half);
      return { ...node, children, sizes: normalizeSizes(sizes) };
    }
    return { ...node, children: node.children.map(insert) };
  };
  const layout = insert(base);
  return depthOf(layout) > MAX_LAYOUT_DEPTH ? document : { ...document, layout };
}

/** Sizes of the split at `path` (child indexes from the root). */
export function resizeSplit(document: PanelWorkspaceDocument, path: readonly number[], sizes: number[]): PanelWorkspaceDocument {
  const update = (node: LayoutNode, depth: number): LayoutNode => {
    if (node.type === "tabs") return node;
    if (depth === path.length) return sizes.length === node.children.length ? { ...node, sizes: normalizeSizes(sizes) } : node;
    return { ...node, children: node.children.map((child, index) => (index === path[depth] ? update(child, depth + 1) : child)) };
  };
  return document.layout ? { ...document, layout: update(document.layout, 0) } : document;
}

export function setTabsCollapsed(document: PanelWorkspaceDocument, tabsId: string, collapsed: boolean): PanelWorkspaceDocument {
  if (!document.layout) return document;
  return { ...document, layout: mapTabs(document.layout, tabsId, (tabs) => (collapsed ? { ...tabs, collapsed: true } : withoutCollapse(tabs))) };
}

export function toggleMaximized(document: PanelWorkspaceDocument, panelId: string): PanelWorkspaceDocument {
  if (document.maximizedPanelId === panelId) return { ...document, maximizedPanelId: null };
  return { ...activatePanel(document, panelId), maximizedPanelId: panelId };
}

// --- Linking and context ------------------------------------------------------------

export function addGroup(document: PanelWorkspaceDocument): { document: PanelWorkspaceDocument; groupId: string | null } {
  if (document.groups.length >= MAX_WORKSPACE_GROUPS) return { document, groupId: null };
  const name = GROUP_NAMES.find((candidate) => !document.groups.some((group) => group.name === candidate)) ?? "Group";
  let index = 1;
  const base = name.toLowerCase().replace(/\s+/g, "-");
  let id = base;
  while (document.groups.some((group) => group.id === id)) id = `${base}-${index += 1}`;
  return { document: { ...document, groups: [...document.groups, { id, name, context: {} }] }, groupId: id };
}

/**
 * Links a panel to a group, or makes it independent. Leaving a group pins what the panel was
 * showing onto the panel itself, so the figures on screen keep their scope.
 */
export function setPanelGroup(document: PanelWorkspaceDocument, panelId: string, groupId: string | null): PanelWorkspaceDocument {
  const panel = document.panels.find((entry) => entry.id === panelId);
  if (!panel || panel.groupId === groupId || (groupId !== null && !document.groups.some((group) => group.id === groupId))) return document;
  if (groupId !== null) return updatePanel(document, panelId, (entry) => ({ ...entry, groupId }));

  const group = document.groups.find((entry) => entry.id === panel.groupId);
  const capability = findCapability(panel.type);
  const overrides: ContextValues = { ...panel.overrides };
  const unresolved = new Set(panel.unresolved ?? []);
  for (const dimension of CONTEXT_DIMENSION_IDS) {
    if (!group || !capability || !capabilityUses(capability, dimension) || overrides[dimension] !== undefined || unresolved.has(dimension)) continue;
    if (group.unresolved?.includes(dimension)) unresolved.add(dimension);
    else if (group.context[dimension] !== undefined) assign(overrides, dimension, group.context[dimension]);
  }
  return updatePanel(document, panelId, (entry) => withUnresolved({ ...entry, groupId: null, overrides }, unresolved));
}

export function setContextValue(
  document: PanelWorkspaceDocument,
  target: ContextTarget,
  dimension: ContextDimension,
  value: ContextValues[ContextDimension] | null
): PanelWorkspaceDocument {
  if (target.kind === "panel") {
    const panel = document.panels.find((entry) => entry.id === target.panelId);
    const capability = panel ? findCapability(panel.type) : null;
    if (!capability || !capabilityUses(capability, dimension)) return document;
    return updatePanel(document, target.panelId, (entry) => {
      const next = applyValue({ context: entry.overrides, unresolved: entry.unresolved }, dimension, value);
      return withUnresolved({ ...entry, overrides: next.context }, new Set(next.unresolved));
    });
  }
  if (target.kind === "group") {
    return { ...document, groups: document.groups.map((group) => (group.id === target.groupId ? applyValue(group, dimension, value) : group)) };
  }
  return applyValue(document, dimension, value);
}

/**
 * A panel reports what the user selected. Only dimensions its capability declares are accepted, and
 * they reach its own linked group. An independent panel changes nothing.
 */
export function publishSelection(document: PanelWorkspaceDocument, panelId: string, selection: ContextValues): PanelWorkspaceDocument {
  const panel = document.panels.find((entry) => entry.id === panelId);
  const capability = panel ? findCapability(panel.type) : null;
  if (!panel || !capability || panel.groupId === null) return document;
  let next = document;
  for (const dimension of capability.emitsSelections) {
    const value = selection[dimension];
    if (value !== undefined) next = setContextValue(next, { kind: "group", groupId: panel.groupId }, dimension, value);
  }
  return next;
}

/** Panels that will follow a selection made in this panel. */
export function followersOf(document: PanelWorkspaceDocument, panelId: string): PanelInstance[] {
  const panel = document.panels.find((entry) => entry.id === panelId);
  const emits = panel ? findCapability(panel.type)?.emitsSelections ?? [] : [];
  if (!panel || panel.groupId === null) return [];
  return document.panels.filter((entry) =>
    entry.id !== panelId
    && entry.groupId === panel.groupId
    && emits.some((dimension) => entry.overrides[dimension] === undefined
      && (findCapability(entry.type)?.acceptsSelections.includes(dimension) ?? false)));
}

// --- Tree helpers ---------------------------------------------------------------------

export function listTabs(node: LayoutNode | null): TabsNode[] {
  if (!node) return [];
  return node.type === "tabs" ? [node] : node.children.flatMap(listTabs);
}

export function findTabsOf(node: LayoutNode | null, panelId: string): TabsNode | null {
  return listTabs(node).find((tabs) => tabs.panelIds.includes(panelId)) ?? null;
}

function firstTabs(node: LayoutNode | null): TabsNode | null {
  return listTabs(node)[0] ?? null;
}

function mapTabs(node: LayoutNode, tabsId: string, update: (tabs: TabsNode) => TabsNode): LayoutNode {
  if (node.type === "tabs") return node.id === tabsId ? update(node) : node;
  return { ...node, children: node.children.map((child) => mapTabs(child, tabsId, update)) };
}

/** Takes a panel out of the tree, closing the space it leaves. */
function detach(node: LayoutNode, panelId: string): LayoutNode | null {
  if (node.type === "tabs") {
    const index = node.panelIds.indexOf(panelId);
    if (index < 0) return node;
    const panelIds = node.panelIds.filter((id) => id !== panelId);
    if (panelIds.length === 0) return null;
    const activePanelId = node.activePanelId === panelId ? panelIds[Math.min(index, panelIds.length - 1)] : node.activePanelId;
    return { ...node, panelIds, activePanelId };
  }
  const children: LayoutNode[] = [];
  const sizes: number[] = [];
  node.children.forEach((child, index) => {
    const kept = detach(child, panelId);
    if (kept) {
      children.push(kept);
      sizes.push(node.sizes[index]);
    }
  });
  if (children.length === 0) return null;
  if (children.length === 1) return children[0];
  return children.length === node.children.length ? { ...node, children } : { ...node, children, sizes: normalizeSizes(sizes) };
}

function withoutWindow(windows: FloatingWindow[], panelId: string): FloatingWindow[] {
  return windows.flatMap((window) => {
    const layout = detach(window.layout, panelId);
    return layout ? [{ ...window, layout }] : [];
  });
}

function depthOf(node: LayoutNode): number {
  return node.type === "tabs" ? 1 : 1 + Math.max(...node.children.map(depthOf));
}

function withoutCollapse(tabs: TabsNode): TabsNode {
  const { collapsed: _collapsed, ...rest } = tabs;
  return rest;
}

function updatePanel(document: PanelWorkspaceDocument, panelId: string, update: (panel: PanelInstance) => PanelInstance): PanelWorkspaceDocument {
  return { ...document, panels: document.panels.map((panel) => (panel.id === panelId ? update(panel) : panel)) };
}

function applyValue<T extends ContextScope>(scope: T, dimension: ContextDimension, value: ContextValues[ContextDimension] | null): T {
  const context = { ...scope.context };
  if (value === null) delete context[dimension];
  else assign(context, dimension, value);
  return withUnresolved({ ...scope, context }, new Set((scope.unresolved ?? []).filter((entry) => entry !== dimension)));
}

type DimensionSet = ReadonlySet<ContextDimension>;

function withUnresolved<T extends { unresolved?: ContextDimension[] }>(target: T, unresolved: DimensionSet): T {
  const { unresolved: _unresolved, ...rest } = target;
  const list = CONTEXT_DIMENSION_IDS.filter((dimension) => unresolved.has(dimension));
  return (list.length ? { ...rest, unresolved: list } : rest) as T;
}

function assign(context: ContextValues, dimension: ContextDimension, value: ContextValues[ContextDimension]): void {
  (context as Record<string, unknown>)[dimension] = value;
}
