import { normalizeArrangement, packArrangement, type Arrangement } from "./workstation-personalization";
// Saved operator layouts: a named snapshot of the workstation arrangement — the
// active route (scope query params and all), the operating scope, the display
// density, and which companion panes are popped out. Serialized through the
// versioned view-state envelope (lib/view-state-envelope.ts) so persistence, the
// version gate, and defensive decode are shared with the rest of the workstation.
//
// User layouts live in localStorage; team presets ship as read-only in-code seeds.
// Restore replays the snapshot: navigate the route, apply density/scope, and
// re-open the recorded companion panes (window positioning across monitors is
// browser-permission-limited, so a restored pop-out may land where the browser
// chooses and be dragged once).
import { COMPANION_PANES } from "@/lib/companion-pane/pane-window";
import { DEFAULT_DENSITY, isDensity, type Density } from "@/lib/density";
import { getLocalStorage } from "@/lib/theme";
import {
  VIEW_STATE_ENVELOPE_VERSION,
  decodeViewStateEnvelope,
  encodeViewStateEnvelope
} from "@/lib/view-state-envelope";
import { mergeOperatingScopes } from "@/lib/operating-scope/persistence";
import { hasExplicitRecordScope, readOperatingScopeFromSearch, type AppShellOperatingScopeInput } from "@/app-shell.operating-scope";

export const SAVED_LAYOUTS_SCREEN = "operator-layout";
export const SAVED_LAYOUTS_STORAGE_KEY = "meridian.workstation.layouts.v1";
/**
 * Ids the operator deliberately removed (delete, or replacing a same-named layout). Host sync deletes
 * only these: a layout that merely fell off the local limit is not a deletion.
 */
export const LAYOUT_DELETIONS_STORAGE_KEY = "meridian.workstation.layouts.deleted.v1";
export const MAX_SAVED_LAYOUTS = 40;
export const MAX_LAYOUT_NAME_LENGTH = 80;
export const MAX_LAYOUT_DESCRIPTION_LENGTH = 200;
// Screen-state tokens plus operating scope can exceed the former 512-character
// limit. The complete layout still has to fit the existing envelope budget.
const MAX_LAYOUT_ROUTE_LENGTH = 4096;

const OPERATING_SCOPE_KEYS = [
  "entityId",
  "fundId",
  "symbol",
  "fundAccountId",
  "runId",
  "provider",
  "from",
  "to",
  "date",
  "asOf"
] as const;

export interface SavedLayoutState {
  /** Route to restore, e.g. `/accounting/reconciliation?fundAccountId=fund-a`. */
  route: string;
  operatingScope: AppShellOperatingScopeInput;
  density: Density;
  /** Optional so previously saved layouts leave the current arrangement unchanged. */
  arrangement?: Arrangement;
  /** Companion pane ids to re-open on restore (see COMPANION_PANES). */
  panes: string[];
}

export type SavedLayoutSource = "user" | "team";

export interface SavedLayout {
  id: string;
  name: string;
  description: string | null;
  source: SavedLayoutSource;
  state: SavedLayoutState;
}

/** Persisted shape of a user layout — the state is carried as an envelope token. */
interface StoredUserLayout {
  id: string;
  name: string;
  description: string | null;
  token: string;
}

// --- Serialization -------------------------------------------------------------

/** Encode a layout's state as a view-state envelope token, or null if oversized. */
export function encodeLayoutStateToken(state: SavedLayoutState): string | null {
  return encodeViewStateEnvelope({
    v: VIEW_STATE_ENVELOPE_VERSION,
    screen: SAVED_LAYOUTS_SCREEN,
    state: serializeLayoutState(state)
  });
}

/** Decode a token back into layout state; bad/foreign/oversized tokens yield null. */
export function decodeLayoutStateToken(token: string | null | undefined): SavedLayoutState | null {
  const envelope = decodeViewStateEnvelope(token);
  if (!envelope || envelope.screen !== SAVED_LAYOUTS_SCREEN) {
    return null;
  }
  return normalizeLayoutState(envelope.state);
}

function serializeLayoutState(state: SavedLayoutState): Record<string, unknown> {
  return {
    route: state.route,
    operatingScope: compactScope(state.operatingScope),
    density: state.density,
    ...(state.arrangement ? { arrangement: packArrangement(state.arrangement) } : {}),
    panes: state.panes
  };
}

// --- Normalization -------------------------------------------------------------

/** Assemble a clean, normalized layout state from raw workstation inputs. */
export function captureLayoutState(input: {
  route: string;
  operatingScope: AppShellOperatingScopeInput;
  density: Density;
  arrangement?: Arrangement;
  panes: string[];
}): SavedLayoutState {
  return {
    route: normalizeRoute(input.route),
    operatingScope: compactScope(input.operatingScope),
    density: isDensity(input.density) ? input.density : DEFAULT_DENSITY,
    ...(input.arrangement ? { arrangement: normalizeArrangement(input.arrangement) } : {}),
    panes: normalizePanes(input.panes)
  };
}

export function normalizeLayoutState(value: unknown): SavedLayoutState | null {
  if (typeof value !== "object" || value === null || Array.isArray(value)) {
    return null;
  }
  const record = value as Record<string, unknown>;
  const route = normalizeRoute(record.route);
  if (!route) {
    return null;
  }
  return {
    route,
    operatingScope: normalizeScope(record.operatingScope),
    density: isDensity(record.density) ? record.density : DEFAULT_DENSITY,
    ...(record.arrangement ? { arrangement: normalizeArrangement(record.arrangement) } : {}),
    panes: normalizePanes(record.panes)
  };
}

/**
 * Only accept internal same-origin app routes — a leading single slash, no
 * protocol-relative `//`, no scheme. Guards restore against navigating off-site
 * from a tampered stored token.
 */
function normalizeRoute(value: unknown): string {
  if (typeof value !== "string") {
    return "";
  }
  const trimmed = value.trim();
  if (
    !trimmed.startsWith("/")
    || trimmed.startsWith("//")
    || trimmed.length > MAX_LAYOUT_ROUTE_LENGTH
    || /[\s]/.test(trimmed)
  ) {
    return "";
  }
  return stripSensitiveQuery(trimmed);
}

// Query parameters that could carry a credential. Layouts are personal workspace state that may
// sync to the host and other devices, so these never enter a saved layout.
const SENSITIVE_QUERY_PARAM = /(token|secret|password|passwd|api[-_]?key|credential|session|auth)/i;

function stripSensitiveQuery(route: string): string {
  const queryStart = route.indexOf("?");
  if (queryStart < 0) {
    return route;
  }
  const hashStart = route.indexOf("#", queryStart);
  const path = route.slice(0, queryStart);
  const query = route.slice(queryStart + 1, hashStart < 0 ? undefined : hashStart);
  const hash = hashStart < 0 ? "" : route.slice(hashStart);
  const params = new URLSearchParams(query);
  const kept = new URLSearchParams();
  let removed = false;
  params.forEach((value, key) => {
    if (SENSITIVE_QUERY_PARAM.test(key)) {
      removed = true;
    } else {
      kept.append(key, value);
    }
  });
  if (!removed) {
    return route;
  }
  const rebuilt = kept.toString();
  return `${path}${rebuilt ? `?${rebuilt}` : ""}${hash}`;
}

function normalizeScope(value: unknown): AppShellOperatingScopeInput {
  if (typeof value !== "object" || value === null || Array.isArray(value)) {
    return {};
  }
  const record = value as Record<string, unknown>;
  const scope: AppShellOperatingScopeInput = {};
  for (const key of OPERATING_SCOPE_KEYS) {
    const raw = record[key];
    if (typeof raw === "string" && raw.trim().length > 0) {
      scope[key] = raw.trim().slice(0, 72);
    }
  }
  return scope;
}

function compactScope(scope: AppShellOperatingScopeInput): AppShellOperatingScopeInput {
  const compacted: AppShellOperatingScopeInput = {};
  for (const key of OPERATING_SCOPE_KEYS) {
    const raw = scope?.[key];
    if (typeof raw === "string" && raw.trim().length > 0) {
      compacted[key] = raw.trim().slice(0, 72);
    }
  }
  return compacted;
}

function normalizePanes(value: unknown): string[] {
  if (!Array.isArray(value)) {
    return [];
  }
  const seen = new Set<string>();
  const result: string[] = [];
  for (const id of value) {
    if (
      typeof id === "string"
      && Object.prototype.hasOwnProperty.call(COMPANION_PANES, id)
      && !seen.has(id)
    ) {
      seen.add(id);
      result.push(id);
    }
  }
  return result;
}

// --- Store (user layouts) ------------------------------------------------------

export function readUserLayouts(storage: Storage | null = getLocalStorage()): SavedLayout[] {
  try {
    const raw = storage?.getItem(SAVED_LAYOUTS_STORAGE_KEY);
    if (!raw) {
      return [];
    }
    const parsed: unknown = JSON.parse(raw);
    if (!Array.isArray(parsed)) {
      return [];
    }
    const layouts: SavedLayout[] = [];
    for (const entry of parsed) {
      const layout = hydrateStoredLayout(entry);
      if (layout) {
        layouts.push(layout);
      }
    }
    return layouts;
  } catch {
    return [];
  }
}

export function writeUserLayouts(
  layouts: SavedLayout[],
  storage: Storage | null = getLocalStorage()
): boolean {
  if (!storage) {
    return false;
  }
  try {
    const stored = layouts
      .slice(0, MAX_SAVED_LAYOUTS)
      .map(toStoredLayout)
      .filter((entry): entry is StoredUserLayout => entry !== null);
    if (stored.length === 0) {
      storage?.removeItem(SAVED_LAYOUTS_STORAGE_KEY);
    } else {
      storage?.setItem(SAVED_LAYOUTS_STORAGE_KEY, JSON.stringify(stored));
    }
    return true;
  } catch {
    // Layout persistence is best-effort when browser storage is blocked.
    return false;
  }
}

/**
 * Insert or replace a layout (matched by id, else by case-insensitive name so
 * re-saving "Month-End Close" overwrites rather than duplicates), newest first.
 */
export function upsertUserLayout(
  layout: SavedLayout,
  storage: Storage | null = getLocalStorage()
): SavedLayout[] {
  const existing = readUserLayouts(storage);
  const normalizedName = layout.name.trim().toLowerCase();
  const replaced = existing.filter(
    (entry) => entry.id !== layout.id && entry.name.trim().toLowerCase() === normalizedName
  );
  const remaining = existing.filter(
    (entry) => entry.id !== layout.id && entry.name.trim().toLowerCase() !== normalizedName
  );
  recordLayoutDeletions(replaced.map((entry) => entry.id), storage);
  const next = [layout, ...remaining].slice(0, MAX_SAVED_LAYOUTS);
  writeUserLayouts(next, storage);
  return next;
}

export function removeUserLayout(
  id: string,
  storage: Storage | null = getLocalStorage()
): SavedLayout[] {
  const next = readUserLayouts(storage).filter((entry) => entry.id !== id);
  writeUserLayouts(next, storage);
  recordLayoutDeletions([id], storage);
  return next;
}

/** Ids deliberately removed on this browser and not yet handed to host sync. */
export function readLayoutDeletions(storage: Storage | null = getLocalStorage()): string[] {
  try {
    const parsed: unknown = JSON.parse(storage?.getItem(LAYOUT_DELETIONS_STORAGE_KEY) ?? "[]");
    return Array.isArray(parsed) ? parsed.filter((id): id is string => typeof id === "string") : [];
  } catch {
    return [];
  }
}

function recordLayoutDeletions(ids: string[], storage: Storage | null): void {
  if (ids.length === 0) {
    return;
  }
  try {
    const next = [...new Set([...readLayoutDeletions(storage), ...ids])].slice(-200);
    storage?.setItem(LAYOUT_DELETIONS_STORAGE_KEY, JSON.stringify(next));
  } catch {
    // Best effort: without the record, sync keeps the host copy rather than deleting it.
  }
}

/** Forget deletions host sync has taken over (only the given ids; later deletions are kept). */
export function clearLayoutDeletions(ids: string[], storage: Storage | null = getLocalStorage()): void {
  if (ids.length === 0) {
    return;
  }
  try {
    const consumed = new Set(ids);
    const next = readLayoutDeletions(storage).filter((id) => !consumed.has(id));
    if (next.length === 0) {
      storage?.removeItem(LAYOUT_DELETIONS_STORAGE_KEY);
    } else {
      storage?.setItem(LAYOUT_DELETIONS_STORAGE_KEY, JSON.stringify(next));
    }
  } catch {
    // Best effort.
  }
}

/** Build a restorable user layout; reject an empty name or an unpersistable state. */
export function createUserLayout(input: {
  id: string;
  name: string;
  description?: string | null;
  state: SavedLayoutState;
}): SavedLayout | null {
  const name = input.name.trim().slice(0, MAX_LAYOUT_NAME_LENGTH);
  if (!name) {
    return null;
  }
  const state = normalizeLayoutState(input.state);
  if (!state || encodeLayoutStateToken(state) === null) {
    return null;
  }
  const description = input.description?.trim().slice(0, MAX_LAYOUT_DESCRIPTION_LENGTH) || null;
  return {
    id: input.id,
    name,
    description,
    source: "user",
    state
  };
}

/** Session-unique id for a new layout, degrading gracefully without crypto. */
export function generateLayoutId(): string {
  const cryptoRef = typeof globalThis !== "undefined" ? globalThis.crypto : undefined;
  if (cryptoRef?.randomUUID) {
    return `layout-${cryptoRef.randomUUID()}`;
  }
  // Fold in Math.random() so rapid successive calls in the same millisecond do not
  // collide (the crypto path above is preferred wherever available).
  return `layout-${Math.abs(hashString(`${Date.now()}-${Math.random()}`))}`;
}

function hashString(text: string): number {
  let hash = 0;
  for (let index = 0; index < text.length; index += 1) {
    hash = (hash << 5) - hash + text.charCodeAt(index);
    hash |= 0;
  }
  return hash;
}

function hydrateStoredLayout(entry: unknown): SavedLayout | null {
  if (typeof entry !== "object" || entry === null) {
    return null;
  }
  const record = entry as Record<string, unknown>;
  const id = typeof record.id === "string" ? record.id : null;
  const name = typeof record.name === "string" ? record.name.trim() : null;
  const token = typeof record.token === "string" ? record.token : null;
  if (!id || !name || !token) {
    return null;
  }
  const state = decodeLayoutStateToken(token);
  if (!state) {
    return null;
  }
  return {
    id,
    name: name.slice(0, MAX_LAYOUT_NAME_LENGTH),
    description: typeof record.description === "string"
      ? record.description.trim().slice(0, MAX_LAYOUT_DESCRIPTION_LENGTH) || null
      : null,
    source: "user",
    state
  };
}

function toStoredLayout(layout: SavedLayout): StoredUserLayout | null {
  const token = encodeLayoutStateToken(layout.state);
  if (!token) {
    return null;
  }
  return {
    id: layout.id,
    name: layout.name,
    description: layout.description,
    token
  };
}

// --- Team presets (read-only seeds) --------------------------------------------

/**
 * Shared team layouts. Read-only: restorable by anyone, never edited or deleted
 * from the switcher. Kept as normalized in-code seeds so they ship with the build.
 */
export const TEAM_LAYOUT_PRESETS: readonly SavedLayout[] = [
  {
    id: "team-month-end-close",
    name: "Month-End Close",
    description: "Reconciliation front and center, live quotes popped out, close calendar in reach.",
    source: "team",
    state: {
      route: "/accounting/reconciliation",
      operatingScope: {},
      density: "compact",
      panes: ["live-quotes"]
    }
  },
  {
    id: "team-trading-morning",
    name: "Trading Morning",
    description: "Trading readiness with the watchlist and live quotes torn off for the open.",
    source: "team",
    state: {
      route: "/trading/readiness",
      operatingScope: {},
      density: "default",
      panes: ["watchlist", "live-quotes"]
    }
  },
  {
    id: "team-reporting-review",
    name: "Reporting Review",
    description: "Report packs with evidence at hand for pack approval and sign-off.",
    source: "team",
    state: {
      route: "/reporting/report-packs",
      operatingScope: {},
      density: "default",
      panes: []
    }
  }
];

export function listTeamLayouts(): SavedLayout[] {
  return TEAM_LAYOUT_PRESETS.map((preset) => ({
    ...preset,
    state: { ...preset.state, panes: [...preset.state.panes] }
  }));
}

// --- Restore -------------------------------------------------------------------

export interface LayoutRestorePlan {
  route: string;
  density: Density;
  operatingScope: AppShellOperatingScopeInput;
  arrangement?: Arrangement;
  panes: string[];
}

/** Pure translation of a layout into the actions restore must perform. */
export function buildLayoutRestorePlan(layout: SavedLayout): LayoutRestorePlan {
  const { pathname, search } = new URL(layout.state.route, "https://workstation.invalid");
  const selection = readOperatingScopeFromSearch(search, pathname);
  return {
    route: layout.state.route,
    density: layout.state.density,
    operatingScope: mergeOperatingScopes(hasExplicitRecordScope(search) ? {} : compactScope(layout.state.operatingScope), selection),
    ...(layout.state.arrangement ? { arrangement: normalizeArrangement(layout.state.arrangement) } : {}),
    panes: normalizePanes(layout.state.panes)
  };
}
