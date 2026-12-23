// Versioned persistence for panel workspaces: decode, migrate, validate and recover.
//
// Kept in step with Meridian.Ui.Services PanelWorkspaceCodec by the shared vectors in
// tests/fixtures/panel-workspaces/conformance.json.
//
// Two rules shape every branch here. A document this build cannot fully understand is refused and
// left untouched. A document that can be repaired says exactly what changed, and context that cannot
// be restored is marked unresolved instead of falling back to a different account, date or record.
import { CONTEXT_DIMENSION_IDS, PANEL_WORKSPACE_CATALOG, capabilityUses, findCapability, findTemplate } from "./catalog";
import type {
  ContextDimension,
  ContextScope,
  ContextValues,
  FloatingWindow,
  LayoutNode,
  PanelGroup,
  PanelInstance,
  PanelWorkspaceDocument,
  TabsNode
} from "./model";

export const PANEL_WORKSPACE_SCHEMA_VERSION = PANEL_WORKSPACE_CATALOG.documentSchemaVersion;
export const MAX_WORKSPACE_CONTENT_LENGTH = 16_000;
export const MAX_WORKSPACE_PANELS = 24;
export const MAX_WORKSPACE_GROUPS = 6;
export const MAX_LAYOUT_DEPTH = 8;
export const MAX_WORKSPACE_NAME_LENGTH = 80;
export const MAX_WORKSPACE_DESCRIPTION_LENGTH = 240;
export const MIN_PANE_SHARE = 0.05;
const MAX_WINDOW_COORDINATE = 100_000;
const RECOVERED_NAME = "Untitled workspace";

export type WorkspaceIssueCode =
  | "malformed"
  | "too-large"
  | "newer-version"
  | "unsupported-version"
  | "migrated"
  | "unknown-field"
  | "invalid-name"
  | "unknown-template"
  | "invalid-context"
  | "unsupported-context"
  | "invalid-group"
  | "unknown-group"
  | "invalid-panel"
  | "duplicate-panel"
  | "missing-capability"
  | "layout-rebuilt"
  | "layout-repaired"
  | "orphan-panel";

export interface WorkspaceIssue {
  code: WorkspaceIssueCode;
  path: string;
  message: string;
}

export interface DecodedWorkspace {
  status: "ok" | "migrated" | "recovered" | "rejected";
  document: PanelWorkspaceDocument | null;
  issues: WorkspaceIssue[];
}

type JsonObject = Record<string, unknown>;

/** Turns a document of version `from` into version `from + 1`. */
export interface WorkspaceMigration {
  from: number;
  migrate(document: JsonObject): JsonObject;
}

/** No released version precedes 1, so there is nothing to migrate yet. */
export const WORKSPACE_MIGRATIONS: readonly WorkspaceMigration[] = [];

export interface DecodeOptions {
  migrations?: readonly WorkspaceMigration[];
  currentVersion?: number;
}

const ID_PATTERN = /^[A-Za-z0-9][A-Za-z0-9._:-]{0,79}$/;
const GUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const EMPTY_GUID = "00000000-0000-0000-0000-000000000000";
const DATE_PATTERN = /^(\d{4})-(\d{2})-(\d{2})$/;
// C0 and C1 controls: the host refuses them, so they never enter a document.
// eslint-disable-next-line no-control-regex
const CONTROL_PATTERN = /[\u0000-\u001f\u007f-\u009f]/;

export function decodeWorkspace(content: string, options: DecodeOptions = {}): DecodedWorkspace {
  const currentVersion = options.currentVersion ?? PANEL_WORKSPACE_SCHEMA_VERSION;
  const migrations = options.migrations ?? WORKSPACE_MIGRATIONS;
  if (content.length > MAX_WORKSPACE_CONTENT_LENGTH) {
    return reject("too-large", "The saved workspace is larger than Meridian accepts.");
  }

  let root: unknown;
  try {
    root = JSON.parse(content);
  } catch {
    return reject("malformed", "The saved workspace is not readable.");
  }
  if (!isObject(root)) {
    return reject("malformed", "The saved workspace is not readable.");
  }

  const savedVersion = root.schemaVersion;
  if (typeof savedVersion !== "number" || !Number.isInteger(savedVersion) || savedVersion < 1) {
    return reject("unsupported-version", "The saved workspace does not say which version it is.");
  }
  if (savedVersion > currentVersion) {
    return reject("newer-version", "This workspace was saved by a newer version of Meridian. It has not been changed.");
  }

  const issues: WorkspaceIssue[] = [];
  let source: JsonObject = root;
  for (let from = savedVersion; from < currentVersion; from += 1) {
    const step = migrations.find((migration) => migration.from === from);
    if (!step) {
      return reject("unsupported-version", `Meridian can no longer read version ${from} workspaces.`);
    }
    source = step.migrate(source);
    issues.push({ code: "migrated", path: "schemaVersion", message: `Updated from version ${from} to ${from + 1}.` });
  }

  if (typeof source.workspaceId !== "string" || !ID_PATTERN.test(source.workspaceId)) {
    return reject("malformed", "The saved workspace has no usable identity.");
  }
  return validate(source, currentVersion, issues);
}

/** Compact JSON for storage. Fixed key order, so an unchanged workspace encodes identically. */
export function encodeWorkspace(document: PanelWorkspaceDocument): string {
  return JSON.stringify({
    schemaVersion: document.schemaVersion,
    workspaceId: document.workspaceId,
    name: document.name,
    description: document.description,
    templateId: document.templateId,
    ...encodeScope(document),
    groups: document.groups.map((group) => ({ id: group.id, name: group.name, ...encodeScope(group) })),
    panels: document.panels.map((panel) => ({
      id: panel.id,
      type: panel.type,
      ...(panel.title ? { title: panel.title } : {}),
      groupId: panel.groupId,
      overrides: orderContext(panel.overrides),
      ...(panel.unresolved?.length ? { unresolved: panel.unresolved } : {})
    })),
    layout: document.layout,
    ...(document.windows?.length ? { windows: document.windows } : {}),
    maximizedPanelId: document.maximizedPanelId,
    inspectorCollapsed: document.inspectorCollapsed
  });
}

/** True when the document can be stored: decoding what would be written gives it back unchanged. */
export function canStoreWorkspace(document: PanelWorkspaceDocument): boolean {
  const content = encodeWorkspace(document);
  return content.length <= MAX_WORKSPACE_CONTENT_LENGTH && decodeWorkspace(content).status !== "rejected";
}

function validate(source: JsonObject, schemaVersion: number, issues: WorkspaceIssue[]): DecodedWorkspace {
  const report = (code: WorkspaceIssueCode, path: string, message: string) => { issues.push({ code, path, message }); };
  dropUnknown(source, ROOT_FIELDS, "", report);

  let name = readText(source.name, MAX_WORKSPACE_NAME_LENGTH);
  if (!name) {
    name = RECOVERED_NAME;
    report("invalid-name", "name", `The saved name could not be used, so this opened as "${RECOVERED_NAME}".`);
  }
  const description = readText(source.description, MAX_WORKSPACE_DESCRIPTION_LENGTH);
  let templateId: string | null = null;
  if (source.templateId !== undefined && source.templateId !== null) {
    templateId = typeof source.templateId === "string" && findTemplate(source.templateId) ? source.templateId : null;
    if (!templateId) {
      report("unknown-template", "templateId", "The template this workspace started from is not available, so it cannot be reset to it.");
    }
  }

  const workspaceScope = readScope(source.context, source.unresolved, "", "context", report);
  const groups = readGroups(source.groups, report);
  const panels = readPanels(source.panels, groups, report);
  const layout = readLayout(source.layout, panels, report);
  const windows = readWindows(source.windows, panels, layout, report);

  let maximizedPanelId: string | null = null;
  if (typeof source.maximizedPanelId === "string") {
    maximizedPanelId = panels.some((panel) => panel.id === source.maximizedPanelId) ? source.maximizedPanelId : null;
    if (!maximizedPanelId) {
      report("layout-repaired", "maximizedPanelId", "The maximized panel is no longer in this workspace.");
    }
  }

  const repaired = issues.some((issue) => issue.code !== "migrated");
  return {
    status: repaired ? "recovered" : issues.length > 0 ? "migrated" : "ok",
    issues,
    document: {
      schemaVersion,
      workspaceId: source.workspaceId as string,
      name,
      description,
      templateId,
      ...workspaceScope,
      groups,
      panels,
      layout,
      ...(windows.length ? { windows } : {}),
      maximizedPanelId,
      inspectorCollapsed: source.inspectorCollapsed === true
    }
  };
}

const ROOT_FIELDS = [
  "schemaVersion", "workspaceId", "name", "description", "templateId", "context", "unresolved",
  "groups", "panels", "layout", "windows", "maximizedPanelId", "inspectorCollapsed"
];
const GROUP_FIELDS = ["id", "name", "context", "unresolved"];
const WINDOW_FIELDS = ["left", "top", "width", "height", "maximized", "layout"];
const PANEL_FIELDS = ["id", "type", "title", "groupId", "overrides", "unresolved"];

type Report = (code: WorkspaceIssueCode, path: string, message: string) => void;

function readGroups(value: unknown, report: Report): PanelGroup[] {
  const groups: PanelGroup[] = [];
  const entries = readArray(value, "groups", "invalid-group", report);
  entries.forEach((entry, index) => {
    const path = `groups[${index}]`;
    const name = isObject(entry) ? readText(entry.name, MAX_WORKSPACE_NAME_LENGTH) : null;
    if (
      !isObject(entry) || !isId(entry.id) || !name
      || groups.length >= MAX_WORKSPACE_GROUPS || groups.some((group) => group.id === entry.id)
    ) {
      report("invalid-group", path, "A linked group could not be restored.");
      return;
    }
    dropUnknown(entry, GROUP_FIELDS, `${path}.`, report);
    groups.push({ id: entry.id, name, ...readScope(entry.context, entry.unresolved, `${path}.`, "context", report) });
  });
  return groups;
}

function readPanels(value: unknown, groups: PanelGroup[], report: Report): PanelInstance[] {
  const panels: PanelInstance[] = [];
  const entries = readArray(value, "panels", "invalid-panel", report);
  entries.forEach((entry, index) => {
    const path = `panels[${index}]`;
    if (!isObject(entry) || !isId(entry.id) || !isId(entry.type) || panels.length >= MAX_WORKSPACE_PANELS) {
      report("invalid-panel", path, "A panel could not be restored.");
      return;
    }
    if (panels.some((panel) => panel.id === entry.id)) {
      report("duplicate-panel", path, "A repeated panel was left out.");
      return;
    }
    dropUnknown(entry, PANEL_FIELDS, `${path}.`, report);
    const capability = findCapability(entry.type);
    const scope = readScope(entry.overrides, entry.unresolved, `${path}.`, "overrides", report);
    const title = readText(entry.title, MAX_WORKSPACE_NAME_LENGTH);
    let unresolved = scope.unresolved ?? [];

    if (!capability) {
      report("missing-capability", `${path}.type`, `The "${entry.type}" panel is not available in this version. Its place is kept.`);
    } else {
      for (const dimension of CONTEXT_DIMENSION_IDS) {
        if (scope.context[dimension] !== undefined && !capabilityUses(capability, dimension)) {
          delete scope.context[dimension];
          report("unsupported-context", `${path}.overrides.${dimension}`, `${capability.title} does not use this context, so its saved value was left out.`);
        }
      }
      unresolved = unresolved.filter((dimension) => capabilityUses(capability, dimension));
    }

    let groupId: string | null = null;
    if (entry.groupId !== undefined && entry.groupId !== null) {
      groupId = groups.some((group) => group.id === entry.groupId) ? entry.groupId as string : null;
      if (!groupId) {
        report("unknown-group", `${path}.groupId`, "This panel's linked group is missing. Choose its context again.");
        // Without its group the panel would silently take the workspace's context instead.
        const lost = CONTEXT_DIMENSION_IDS.filter((dimension) =>
          scope.context[dimension] === undefined && (!capability || capabilityUses(capability, dimension)));
        unresolved = CONTEXT_DIMENSION_IDS.filter((dimension) => unresolved.includes(dimension) || lost.includes(dimension));
      }
    }

    panels.push({
      id: entry.id,
      type: entry.type,
      ...(title ? { title } : {}),
      groupId,
      overrides: scope.context,
      ...(unresolved.length ? { unresolved } : {})
    });
  });
  return panels;
}

// --- Context ------------------------------------------------------------------

function readScope(value: unknown, unresolvedValue: unknown, prefix: string, field: string, report: Report): ContextScope {
  const context: ContextValues = {};
  const failed = new Set<ContextDimension>();
  if (value !== undefined && value !== null) {
    if (!isObject(value)) {
      CONTEXT_DIMENSION_IDS.forEach((dimension) => failed.add(dimension));
      report("invalid-context", `${prefix}${field}`, "The saved context could not be read. Choose it again.");
    } else {
      dropUnknown(value, CONTEXT_DIMENSION_IDS, `${prefix}${field}.`, report);
      for (const dimension of CONTEXT_DIMENSION_IDS) {
        const raw = value[dimension];
        if (raw === undefined || raw === null) continue;
        const parsed = readContextValue(dimension, raw);
        if (parsed === null) {
          failed.add(dimension);
          report("invalid-context", `${prefix}${field}.${dimension}`, "A saved context value could not be read. Choose it again.");
        } else {
          (context as JsonObject)[dimension] = parsed;
        }
      }
    }
  }
  if (Array.isArray(unresolvedValue)) {
    CONTEXT_DIMENSION_IDS.filter((dimension) => unresolvedValue.includes(dimension)).forEach((dimension) => failed.add(dimension));
  }
  const unresolved = CONTEXT_DIMENSION_IDS.filter((dimension) => failed.has(dimension));
  return { context, ...(unresolved.length ? { unresolved } : {}) };
}

/** A clean copy of one context value, or null when it is not valid. */
export function readContextValue(dimension: ContextDimension, raw: unknown): ContextValues[ContextDimension] | null {
  if (dimension === "asOf") {
    return isDate(raw) ? raw : null;
  }
  if (!isObject(raw)) return null;
  if (dimension === "dateRange") {
    return isDate(raw.from) && isDate(raw.to) && raw.from <= raw.to ? { from: raw.from, to: raw.to } : null;
  }

  const label = readText(raw.label, 160);
  const id = readText(raw.id, 160);
  if (!label || !id) return null;
  switch (dimension) {
    case "instrument": {
      const symbol = readText(raw.symbol, 40);
      return isGuid(id) ? { id: id.toLowerCase(), label, ...(symbol ? { symbol } : {}) } : null;
    }
    case "account":
      return isGuid(id) ? { id: id.toLowerCase(), label } : null;
    case "portfolio":
      return { id, label };
    case "strategy": {
      const runId = readText(raw.runId, 160);
      return { id, label, ...(runId ? { runId } : {}) };
    }
    case "dataset": {
      const identity = readText(raw.identity, 200);
      return { id, label, ...(identity ? { identity } : {}) };
    }
  }
}

function encodeScope(scope: ContextScope) {
  return {
    context: orderContext(scope.context),
    ...(scope.unresolved?.length ? { unresolved: scope.unresolved } : {})
  };
}

function orderContext(context: ContextValues): ContextValues {
  const ordered: JsonObject = {};
  for (const dimension of CONTEXT_DIMENSION_IDS) {
    if (context[dimension] !== undefined) ordered[dimension] = context[dimension];
  }
  return ordered;
}

// --- Layout ---------------------------------------------------------------------

interface ReadTree {
  /** Null when nothing in it could be read. */
  tree: LayoutNode | null;
  placed: ReadonlySet<string>;
  repaired: boolean;
}

function readTree(value: unknown, known: ReadonlySet<string>, usedTabIds: Iterable<string>): ReadTree {
  const placed = new Set<string>();
  const tabIds = new Set(usedTabIds);
  let repaired = false;
  let readable = true;

  const visit = (node: unknown, depth: number): LayoutNode | null => {
    if (depth > MAX_LAYOUT_DEPTH || !isObject(node)) {
      readable = false;
      return null;
    }
    if (node.type === "tabs" && Array.isArray(node.panelIds)) {
      const panelIds: string[] = [];
      for (const id of node.panelIds) {
        if (typeof id === "string" && known.has(id) && !placed.has(id)) {
          placed.add(id);
          panelIds.push(id);
        } else {
          repaired = true;
        }
      }
      if (panelIds.length === 0) {
        repaired = true;
        return null;
      }
      let id = isId(node.id) && !tabIds.has(node.id) ? node.id : null;
      if (!id) {
        repaired = true;
        id = nextTabsId(tabIds);
      }
      tabIds.add(id);
      let activePanelId = panelIds[0];
      if (typeof node.activePanelId === "string" && panelIds.includes(node.activePanelId)) {
        activePanelId = node.activePanelId;
      } else {
        repaired = true;
      }
      return { type: "tabs", id, panelIds, activePanelId, ...(node.collapsed === true ? { collapsed: true } : {}) };
    }
    if (node.type === "split" && Array.isArray(node.children) && (node.orientation === "row" || node.orientation === "column")) {
      const rawSizes = Array.isArray(node.sizes) ? node.sizes : [];
      const sizesUsable = rawSizes.length === node.children.length
        && rawSizes.every((size) => typeof size === "number" && Number.isFinite(size) && size > 0);
      if (!sizesUsable) repaired = true;
      const children: LayoutNode[] = [];
      const sizes: number[] = [];
      node.children.forEach((child, index) => {
        const parsed = visit(child, depth + 1);
        if (parsed) {
          children.push(parsed);
          sizes.push(sizesUsable ? rawSizes[index] as number : 1);
        }
      });
      if (children.length === 0) {
        repaired = true;
        return null;
      }
      if (children.length === 1) {
        repaired = true;
        return children[0];
      }
      return { type: "split", orientation: node.orientation, sizes: normalizeSizes(sizes), children };
    }
    readable = false;
    return null;
  };

  const tree = visit(value, 1);
  return { tree: readable ? tree : null, placed, repaired };
}

function readLayout(value: unknown, panels: PanelInstance[], report: Report): LayoutNode | null {
  if (panels.length === 0) return null;
  const { tree, placed, repaired } = readTree(value, new Set(panels.map((panel) => panel.id)), []);
  let layout = tree;
  if (!layout) {
    report("layout-rebuilt", "layout", "The saved arrangement could not be read. Every panel is kept, in one tab group.");
    return { type: "tabs", id: "tabs-1", panelIds: panels.map((panel) => panel.id), activePanelId: panels[0].id };
  }
  if (repaired) {
    report("layout-repaired", "layout", "Part of the saved arrangement was repaired.");
  }
  for (const panel of panels) {
    if (placed.has(panel.id)) continue;
    report("orphan-panel", "layout", "A panel had no place in the saved arrangement and was added to the first tab group.");
    layout = mapFirstTabs(layout, (tabs) => ({ ...tabs, panelIds: [...tabs.panelIds, panel.id] }));
  }
  return layout;
}

/** A window that cannot be restored is left out. Its panels are still placed in the main layout. */
function readWindows(value: unknown, panels: PanelInstance[], layout: LayoutNode | null, report: Report): FloatingWindow[] {
  const windows: FloatingWindow[] = [];
  const free = new Set(panels.map((panel) => panel.id));
  // Tab group ids are unique across the workspace, so a group can move between windows.
  const tabIds = new Set(tabIdsOf(layout));
  readArray(value, "windows", "layout-repaired", report).forEach((entry, index) => {
    const path = `windows[${index}]`;
    const source = isObject(entry) ? entry : {};
    const left = readCoordinate(source.left, -MAX_WINDOW_COORDINATE);
    const top = readCoordinate(source.top, -MAX_WINDOW_COORDINATE);
    const width = readCoordinate(source.width, 1);
    const height = readCoordinate(source.height, 1);
    const { tree, placed, repaired } = readTree(source.layout, free, tabIds);
    if (left === null || top === null || width === null || height === null || !tree) {
      report("layout-repaired", path, "A separate window could not be restored. Its panels are in the main window.");
      return;
    }
    dropUnknown(source, WINDOW_FIELDS, `${path}.`, report);
    if (repaired) report("layout-repaired", path, "Part of a separate window was repaired.");
    placed.forEach((id) => free.delete(id));
    tabIdsOf(tree).forEach((id) => tabIds.add(id));
    windows.push({ left, top, width, height, ...(source.maximized === true ? { maximized: true } : {}), layout: tree });
  });
  return windows;
}

function readCoordinate(value: unknown, minimum: number): number | null {
  if (typeof value !== "number") return null;
  const rounded = Math.floor(value + 0.5);
  return rounded >= minimum && rounded <= MAX_WINDOW_COORDINATE ? rounded : null;
}

export function tabIdsOf(node: LayoutNode | null): string[] {
  if (!node) return [];
  return node.type === "tabs" ? [node.id] : node.children.flatMap(tabIdsOf);
}

/** Shares that add up to 1. Sizes already within range are only rounded, so a stored layout is stable. */
export function normalizeSizes(sizes: number[]): number[] {
  const total = sizes.reduce((sum, size) => sum + size, 0);
  // Lifting only the unusably small panes keeps a stored layout stable when it is read again.
  const shares = sizes.map((size) => (size / total < MIN_PANE_SHARE / 2.5 ? MIN_PANE_SHARE : size / total));
  const shareTotal = shares.reduce((sum, share) => sum + share, 0);
  return shares.map((share) => Math.round((share / shareTotal) * 10_000) / 10_000);
}

export function nextTabsId(taken: ReadonlySet<string>): string {
  let index = 1;
  while (taken.has(`tabs-${index}`)) index += 1;
  return `tabs-${index}`;
}

function mapFirstTabs(node: LayoutNode, update: (tabs: TabsNode) => TabsNode): LayoutNode {
  if (node.type === "tabs") return update(node);
  return { ...node, children: node.children.map((child, index) => (index === 0 ? mapFirstTabs(child, update) : child)) };
}

// --- Primitives -----------------------------------------------------------------

function reject(code: WorkspaceIssueCode, message: string): DecodedWorkspace {
  return { status: "rejected", document: null, issues: [{ code, path: "", message }] };
}

function readArray(value: unknown, path: string, code: WorkspaceIssueCode, report: Report): unknown[] {
  if (Array.isArray(value)) return value;
  if (value !== undefined && value !== null) report(code, path, "Part of the saved workspace could not be read.");
  return [];
}

function dropUnknown(source: JsonObject, allowed: readonly string[], prefix: string, report: Report): void {
  for (const key of Object.keys(source)) {
    if (!allowed.includes(key)) {
      report("unknown-field", `${prefix}${key.slice(0, 60)}`, "A setting this version does not recognise was left out.");
    }
  }
}

function readText(value: unknown, maximum: number): string | null {
  if (typeof value !== "string") return null;
  const text = value.trim();
  return text.length > 0 && text.length <= maximum && !CONTROL_PATTERN.test(text) ? text : null;
}

function isId(value: unknown): value is string {
  return typeof value === "string" && ID_PATTERN.test(value);
}

function isGuid(value: string): boolean {
  return GUID_PATTERN.test(value) && value !== EMPTY_GUID;
}

export function isDate(value: unknown): value is string {
  const match = typeof value === "string" ? DATE_PATTERN.exec(value) : null;
  if (!match) return false;
  const date = new Date(`${value}T00:00:00Z`);
  return !Number.isNaN(date.getTime()) && date.toISOString().slice(0, 10) === value && match[1] >= "1900";
}

function isObject(value: unknown): value is JsonObject {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}
