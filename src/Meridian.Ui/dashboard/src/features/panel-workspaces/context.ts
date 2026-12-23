// Resolves the context one panel actually works with, and says where each part came from.
//
// Kept in step with Meridian.Ui.Services PanelContextResolver by the shared conformance vectors.
import { CONTEXT_DIMENSION_IDS, capabilityUses, dimensionLabel, findCapability, isFinancialScope } from "./catalog";
import type { ContextDimension, ContextScope, ContextValues, PanelGroup, PanelInstance, PanelWorkspaceDocument } from "./model";

/**
 * - `inherited`: from the linked group or the workspace.
 * - `overridden`: set on this panel only.
 * - `unsupported`: set around the panel, but this panel cannot apply it.
 * - `unresolved`: needed or saved, but there is no value that can safely be used.
 * - `not-set`: optional and not chosen.
 */
export type ContextState = "inherited" | "overridden" | "unsupported" | "unresolved" | "not-set";
export type ContextSource = "panel" | "group" | "workspace" | null;
export type UnresolvedReason =
  | "missing"
  | "not-restored"
  | "stale-identity"
  | "as-of-in-future"
  | "range-after-as-of";

export interface ResolvedDimension {
  dimension: ContextDimension;
  state: ContextState;
  source: ContextSource;
  /** The value in force; null unless inherited or overridden. */
  value: ContextValues[ContextDimension] | null;
  /** The value that exists but is not being applied (unsupported or unresolved). */
  withheld: ContextValues[ContextDimension] | null;
  reason: UnresolvedReason | null;
}

export interface ResolvedPanelContext {
  dimensions: ResolvedDimension[];
  /** Only values that are in force. */
  values: ContextValues;
  /** False while anything the panel uses is unresolved, or its capability is missing. */
  canLoad: boolean;
  /** Changes exactly when the values in force change. */
  key: string;
}

export interface ResolveOptions {
  /** Identities a source has reported as no longer existing. */
  staleIdentities?: ReadonlySet<string>;
  /** Today's date (UTC), for refusing an as-of date that has not happened. */
  today: string;
}

/** Stable key for "this record", ignoring its label. Null for dates, which cannot go stale. */
export function identityKey(dimension: ContextDimension, value: ContextValues[ContextDimension] | null | undefined): string | null {
  if (!value || typeof value !== "object" || !("id" in value)) return null;
  return "runId" in value && value.runId ? `${dimension}:${value.id}|${value.runId}` : `${dimension}:${value.id}`;
}

export function resolvePanelContext(
  document: PanelWorkspaceDocument,
  panel: PanelInstance,
  options: ResolveOptions
): ResolvedPanelContext {
  const capability = findCapability(panel.type);
  const group = panel.groupId ? document.groups.find((entry) => entry.id === panel.groupId) ?? null : null;
  const own: ContextScope = { context: panel.overrides, unresolved: panel.unresolved };

  const dimensions = CONTEXT_DIMENSION_IDS.map((dimension): ResolvedDimension => {
    const found = lookUp(dimension, own, group, document);
    const base = { dimension, source: found.source, value: null, withheld: found.value, reason: null };
    if (!capability || !capabilityUses(capability, dimension)) {
      return found.value !== null || found.lost ? { ...base, state: "unsupported" } : notSet(dimension);
    }
    if (found.lost) return { ...base, state: "unresolved", reason: "not-restored" };
    if (found.value === null) {
      return capability.requiredContext.includes(dimension)
        ? { ...base, state: "unresolved", reason: "missing" }
        : notSet(dimension);
    }
    const key = identityKey(dimension, found.value);
    if (key && options.staleIdentities?.has(key)) return { ...base, state: "unresolved", reason: "stale-identity" };
    if (dimension === "asOf" && (found.value as string) > options.today) {
      return { ...base, state: "unresolved", reason: "as-of-in-future" };
    }
    return { ...base, state: found.source === "panel" ? "overridden" : "inherited", value: found.value, withheld: null };
  });

  const asOf = dimensions.find((entry) => entry.dimension === "asOf")?.value as string | null;
  const range = dimensions.find((entry) => entry.dimension === "dateRange");
  if (asOf && range?.value && (range.value as { from: string }).from > asOf) {
    Object.assign(range, { state: "unresolved", reason: "range-after-as-of", withheld: range.value, value: null });
  }

  const values: Record<string, unknown> = {};
  for (const entry of dimensions) {
    if (entry.value !== null) values[entry.dimension] = entry.value;
  }
  return {
    dimensions,
    values: values as ContextValues,
    canLoad: capability !== null && dimensions.every((entry) => entry.state !== "unresolved"),
    key: JSON.stringify(values)
  };
}

function notSet(dimension: ContextDimension): ResolvedDimension {
  return { dimension, state: "not-set", source: null, value: null, withheld: null, reason: null };
}

/** The nearest scope that says anything about the dimension, including "this could not be restored". */
function lookUp(
  dimension: ContextDimension,
  own: ContextScope,
  group: PanelGroup | null,
  workspace: ContextScope
): { source: ContextSource; value: ContextValues[ContextDimension] | null; lost: boolean } {
  const scopes: [Exclude<ContextSource, null>, ContextScope | null][] = [["panel", own], ["group", group], ["workspace", workspace]];
  for (const [source, scope] of scopes) {
    if (!scope) continue;
    const value = scope.context[dimension] ?? null;
    const lost = scope.unresolved?.includes(dimension) ?? false;
    if (lost || value !== null) return { source, value, lost };
  }
  return { source: null, value: null, lost: false };
}

export function formatContextValue(dimension: ContextDimension, value: ContextValues[ContextDimension] | null): string {
  if (!value) return "";
  if (dimension === "asOf") return value as string;
  if (dimension === "dateRange") {
    const range = value as { from: string; to: string };
    return `${range.from} to ${range.to}`;
  }
  const record = value as { label: string; symbol?: string };
  return record.symbol && record.symbol !== record.label ? `${record.label} (${record.symbol})` : record.label;
}

export function describeSource(entry: ResolvedDimension, group: PanelGroup | null): string {
  switch (entry.source) {
    case "panel": return "this panel";
    case "group": return group?.name ?? "linked group";
    case "workspace": return "the workspace";
    default: return "";
  }
}

/** One plain sentence for a context entry, used for tooltips, the inspector and screen readers. */
export function describeContext(entry: ResolvedDimension, group: PanelGroup | null): string {
  const label = dimensionLabel(entry.dimension);
  const from = describeSource(entry, group);
  switch (entry.state) {
    case "inherited":
      return `${label}: ${formatContextValue(entry.dimension, entry.value)}, from ${from}.`;
    case "overridden":
      return `${label}: ${formatContextValue(entry.dimension, entry.value)}, set on this panel only.`;
    case "unsupported": {
      const value = formatContextValue(entry.dimension, entry.withheld);
      const effect = isFinancialScope(entry.dimension) ? " The figures here are not limited by it." : "";
      return `${label}: ${value ? `${value} is` : "this is"} set for ${from}, but this panel cannot apply it.${effect}`;
    }
    case "unresolved":
      return `${label}: ${UNRESOLVED_MESSAGES[entry.reason ?? "missing"]}`;
    case "not-set":
      return `${label}: not set.`;
  }
}

const UNRESOLVED_MESSAGES: Record<UnresolvedReason, string> = {
  missing: "choose a value to load this panel.",
  "not-restored": "the saved value could not be restored. Choose it again.",
  "stale-identity": "the saved record no longer exists or is no longer available to you.",
  "as-of-in-future": "the as-of date has not happened yet.",
  "range-after-as-of": "the date range starts after the as-of date."
};
