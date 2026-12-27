import { WORKSPACES, UNWIRED_WORKSTATION_ROUTES, workspacePath } from "@/lib/workspace";
import { WORKSPACE_NAVIGATION_FEATURES } from "@/lib/workstation-features";
import type { WorkspaceKey } from "@/types";

export type InspectorLayout = "standard" | "wide" | "below";
export interface Arrangement {
  compact: boolean;
  order: WorkspaceKey[];
  pages: Partial<Record<WorkspaceKey, string[]>>;
  inspectors: Partial<Record<WorkspaceKey, InspectorLayout>>;
}

export interface PersonalPreferences {
  start: WorkspaceKey | null;
  favorites: string[];
  arrangement: Arrangement;
}

export function preferenceKey(owner: string) {
  return "meridian.personal.v1:" + owner;
}

function object(value: unknown): Record<string, unknown> {
  return value && typeof value === "object" && !Array.isArray(value) ? value as Record<string, unknown> : {};
}

function allowlisted<T extends string>(value: unknown, allowed: readonly T[]): T[] {
  if (!Array.isArray(value)) return [];
  return [...new Set(value.filter((item): item is T => allowed.includes(item)))];
}

function catalog(key: WorkspaceKey) {
  return WORKSPACE_NAVIGATION_FEATURES[key].map(item => item.route).filter(route => !UNWIRED_WORKSTATION_ROUTES.has(route));
}

export function normalizeArrangement(input?: unknown): Arrangement {
  const raw = object(input);
  const keys = WORKSPACES.map(workspace => workspace.key);
  const order = allowlisted(raw.order, keys);
  const pages: Arrangement["pages"] = {};
  const inspectors: Arrangement["inspectors"] = {};
  for (const key of keys) {
    const suffixes = object(raw.pageSuffixes)[key];
    const candidates = Array.isArray(suffixes)
      ? suffixes.filter(suffix => typeof suffix === "string").map(suffix => workspacePath(key) + suffix)
      : object(raw.pages)[key];
    const routes = allowlisted(candidates, catalog(key));
    if (routes.length) pages[key] = routes;
    const layout = object(raw.inspectors)[key];
    if (layout === "wide" || layout === "below") inspectors[key] = layout;
  }
  return { compact: raw.compact === true, order: [...order, ...keys.filter(key => !order.includes(key))], pages, inspectors };
}

export function normalizePreferences(value?: unknown): PersonalPreferences {
  const raw = object(value);
  const arrangement = normalizeArrangement(raw.arrangement);
  return {
    start: arrangement.order.find(key => key === raw.start) ?? null,
    favorites: allowlisted(raw.favorites, arrangement.order.flatMap(catalog)),
    arrangement
  };
}

export function ordered<T>(items: readonly T[], keys: readonly string[] = [], id: (item: T) => string): T[] {
  const rank = new Map(keys.map((key, index) => [key, index]));
  return [...items].sort((a, b) => (rank.get(id(a)) ?? keys.length) - (rank.get(id(b)) ?? keys.length));
}

export function move<T>(items: T[], index: number, offset: number) {
  const target = index + offset;
  if (index < 0 || index >= items.length || target < 0 || target >= items.length) return items;
  const result = [...items];
  result.splice(target, 0, ...result.splice(index, 1));
  return result;
}

// Avoid repeating the workspace path for every page in the bounded saved-layout envelope.
// Route suffixes stay stable if the catalog is reordered or gains another page.
export function packArrangement(value: Arrangement) {
  const { pages, ...settings } = normalizeArrangement(value);
  const pageSuffixes: Arrangement["pages"] = {};
  for (const key of settings.order) {
    if (pages[key]) pageSuffixes[key] = pages[key].map(route => route.slice(workspacePath(key).length));
  }
  return { ...settings, pageSuffixes };
}
