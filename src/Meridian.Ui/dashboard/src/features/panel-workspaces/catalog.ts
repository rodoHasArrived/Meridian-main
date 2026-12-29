// The governed panel capability registry, shared with the desktop workstation.
//
// The JSON lives in Meridian.Contracts, where the desktop reads it. The import below is generated from it, so both clients read one definition
// of what a panel needs, accepts, publishes and offers. A panel type that is not in the registry
// cannot be added to a workspace, and a saved workspace that names one keeps it as a placeholder.
import { PANEL_WORKSPACE_CATALOG_DATA as catalogJson } from "@/lib/panel-workspace-catalog.generated";
import type { ContextDimension, LayoutNode, PanelGroup, PanelInstance } from "./model";

export interface ContextDimensionDefinition {
  id: ContextDimension;
  label: string;
  description: string;
  /** Changing this dimension changes which money, holdings or knowledge date a figure describes. */
  financialScope: boolean;
}

export interface PanelAction {
  id: string;
  label: string;
  /** Panels may only reload themselves or open an existing screen. There is no execute kind. */
  kind: "refresh" | "navigate";
  route?: string;
  desktopPageTag?: string;
}

export interface PanelCapability {
  id: string;
  title: string;
  description: string;
  category: string;
  keywords: string[];
  hosts: ("browser" | "desktop")[];
  authority: "read-only";
  requiredContext: ContextDimension[];
  optionalContext: ContextDimension[];
  acceptsSelections: ContextDimension[];
  emitsSelections: ContextDimension[];
  actions: PanelAction[];
  /** Any one of these lets the host answer. The host decides; this only explains a refusal. */
  readPermissions: string[];
  limitations: string[];
}

export interface WorkspaceTemplate {
  id: string;
  name: string;
  description: string;
  groups: PanelGroup[];
  panels: PanelInstance[];
  layout: LayoutNode;
}

interface PanelWorkspaceCatalog {
  catalogVersion: number;
  documentSchemaVersion: number;
  contextDimensions: ContextDimensionDefinition[];
  panels: PanelCapability[];
  templates: WorkspaceTemplate[];
}

export const PANEL_WORKSPACE_CATALOG = catalogJson as unknown as PanelWorkspaceCatalog;

export const CONTEXT_DIMENSIONS: readonly ContextDimensionDefinition[] = PANEL_WORKSPACE_CATALOG.contextDimensions;
export const CONTEXT_DIMENSION_IDS: readonly ContextDimension[] = CONTEXT_DIMENSIONS.map((entry) => entry.id);

const capabilities = new Map(PANEL_WORKSPACE_CATALOG.panels.map((panel) => [panel.id, panel]));
const dimensions = new Map(CONTEXT_DIMENSIONS.map((entry) => [entry.id, entry]));

export function findCapability(type: string): PanelCapability | null {
  return capabilities.get(type) ?? null;
}

export function findTemplate(templateId: string | null | undefined): WorkspaceTemplate | null {
  return PANEL_WORKSPACE_CATALOG.templates.find((template) => template.id === templateId) ?? null;
}

export function dimensionLabel(dimension: ContextDimension): string {
  return dimensions.get(dimension)?.label ?? dimension;
}

export function isFinancialScope(dimension: ContextDimension): boolean {
  return dimensions.get(dimension)?.financialScope ?? false;
}

export function capabilityUses(capability: PanelCapability, dimension: ContextDimension): boolean {
  return capability.requiredContext.includes(dimension) || capability.optionalContext.includes(dimension);
}

/** Panels this client can show whose title, description, category or keywords match every word. */
export function searchPanels(query: string, host: "browser" | "desktop" = "browser"): PanelCapability[] {
  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  return PANEL_WORKSPACE_CATALOG.panels.filter((panel) => {
    if (!panel.hosts.includes(host)) return false;
    const text = [panel.title, panel.description, panel.category, ...panel.keywords].join(" ").toLowerCase();
    return words.every((word) => text.includes(word));
  });
}
