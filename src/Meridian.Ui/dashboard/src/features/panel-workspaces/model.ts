// The panel workspace document: a versioned, presentation-only description of panels, how they are
// arranged and which context they share. It never holds figures, permissions or actions.

export type ContextDimension = "instrument" | "portfolio" | "account" | "strategy" | "dateRange" | "asOf" | "dataset";

export interface ContextValues {
  instrument?: { id: string; label: string; symbol?: string };
  portfolio?: { id: string; label: string };
  account?: { id: string; label: string };
  strategy?: { id: string; label: string; runId?: string };
  dateRange?: { from: string; to: string };
  /** A calendar date: records as they stood at the end of that UTC day. */
  asOf?: string;
  dataset?: { id: string; label: string; identity?: string };
}

export type ContextValue<D extends ContextDimension = ContextDimension> = NonNullable<ContextValues[D]>;

/** Somewhere context can be set: the workspace, a linked group, or one panel's own overrides. */
export interface ContextScope {
  context: ContextValues;
  /** Dimensions whose saved value could not be restored. They block rather than fall through. */
  unresolved?: ContextDimension[];
}

export interface PanelGroup extends ContextScope {
  id: string;
  name: string;
}

export interface PanelInstance {
  id: string;
  type: string;
  title?: string;
  /** Null for an independent panel, which takes no context from any group. */
  groupId: string | null;
  overrides: ContextValues;
  unresolved?: ContextDimension[];
}

export interface TabsNode {
  type: "tabs";
  id: string;
  panelIds: string[];
  activePanelId: string;
  collapsed?: boolean;
}

export interface SplitNode {
  type: "split";
  orientation: "row" | "column";
  sizes: number[];
  children: LayoutNode[];
}

export type LayoutNode = TabsNode | SplitNode;

/**
 * A window the desktop shows some panels in. The browser has none: it shows these panels at their
 * place in the main layout and keeps this for the desktop.
 */
export interface FloatingWindow {
  left: number;
  top: number;
  width: number;
  height: number;
  /** Fills its screen. The position and size are then the ones it returns to. */
  maximized?: boolean;
  layout: LayoutNode;
}

export interface PanelWorkspaceDocument extends ContextScope {
  schemaVersion: number;
  workspaceId: string;
  name: string;
  description: string | null;
  templateId: string | null;
  groups: PanelGroup[];
  panels: PanelInstance[];
  /** Places every panel. Null only when there are no panels. */
  layout: LayoutNode | null;
  /** Absent when there are none. A panel is in at most one. */
  windows?: FloatingWindow[];
  maximizedPanelId: string | null;
  inspectorCollapsed: boolean;
}
