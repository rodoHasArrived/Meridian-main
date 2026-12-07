// Local-first sync of the operator's saved layouts with their Meridian host.
//
// Layouts are personal workspace state: the operator's own presentation context, never financial
// records. They are edited locally (offline included) and exchanged with the host by the revision
// the host assigns; the browser clock never orders anything.
//
// Contract (see docs/adr/037-local-first-personal-workspace-authority.md):
// - Local first. Every edit lands in localStorage immediately; the host is reached opportunistically.
// - Outbox. Local edits become outbox entries with a stable change id. An entry is marked attempted,
//   with its base revision fixed, and persisted *before* it is sent, so a retry after a crash or a
//   lost acknowledgment resends the identical change and the host answers "already-applied".
// - Checkpoints. An outbox entry is removed only after the host accepted it; the pull watermark is
//   advanced only after pulled items were written to local storage.
// - Conflicts. A change the host refuses because the layout moved on is never retried blindly and
//   never overwrites: the host's version takes the original slot and the local version is kept as a
//   "(conflict copy)" layout, with a notice to the operator.
// - Host binding. The first host a browser syncs with is recorded by installation id. A different
//   installation (a copied research host, another environment) is not synced with until the
//   operator explicitly chooses to use it.
import {
  MAX_LAYOUT_DESCRIPTION_LENGTH,
  MAX_LAYOUT_NAME_LENGTH,
  MAX_SAVED_LAYOUTS,
  clearLayoutDeletions,
  decodeLayoutStateToken,
  readLayoutDeletions,
  encodeLayoutStateToken,
  readUserLayouts,
  writeUserLayouts,
  type SavedLayout
} from "@/lib/saved-layouts";
import type {
  HostIdentity,
  PersonalWorkspaceChangeRequest,
  PersonalWorkspaceChangeResult,
  PersonalWorkspaceItem,
  PersonalWorkspaceSnapshot
} from "@/types/local-first-workspace";

export const WORKSPACE_SYNC_STORAGE_KEY = "meridian.workstation.workspace-sync.v1";
export const SAVED_LAYOUT_KIND = "saved-layout";
export const SUPPORTED_SYNC_PROTOCOL_VERSION = 1;
const MAX_CONFLICT_NOTICES = 20;
const CONFLICT_COPY_SUFFIX = " (conflict copy)";
const DELETED_KEY = "\u0000deleted";

export interface WorkspaceSyncRemote {
  getHostIdentity(): Promise<HostIdentity>;
  list(since: number): Promise<PersonalWorkspaceSnapshot>;
  put(itemId: string, change: PersonalWorkspaceChangeRequest): Promise<PersonalWorkspaceChangeResult>;
}

interface KnownItem {
  /** Host revision this browser last acknowledged for the item. */
  revision: number;
  /** Name and content (or the deletion marker) of that revision. */
  key: string;
  /** False when the host holds it but the local layout limit kept it off this browser. */
  held: boolean;
}

export interface OutboxEntry {
  changeId: string;
  itemId: string;
  deleted: boolean;
  name: string | null;
  content: string | null;
  key: string;
  /** Fixed (and persisted) when first attempted; a retry resends it unchanged. */
  baseRevision: number | null;
  attempted: boolean;
}

export interface ConflictNotice {
  itemId: string;
  name: string;
  /** Id of the layout holding this browser's version, when one was kept. */
  copyId: string | null;
  kind: "edited-elsewhere" | "deleted-elsewhere" | "edited-elsewhere-after-local-delete" | "rejected";
}

export interface WorkspaceSyncState {
  v: 1;
  deviceId: string;
  boundInstallationId: string | null;
  boundEnvironment: string | null;
  /** The signed-in operator's workspace fingerprint these layouts sync for. */
  boundOperator: string | null;
  watermark: number;
  items: Record<string, KnownItem>;
  outbox: OutboxEntry[];
  conflicts: ConflictNotice[];
  lastSyncedAt: string | null;
}

export type WorkspaceSyncMode =
  | "synced"
  | "pending"
  | "offline"
  | "host-changed"
  | "other-operator"
  | "unsupported-host"
  | "unavailable";

export interface WorkspaceSyncStatus {
  mode: WorkspaceSyncMode;
  pendingCount: number;
  conflicts: ConflictNotice[];
  boundInstallationId: string | null;
  boundEnvironment: string | null;
  /** Set when the reachable host is a different installation from the bound one. */
  currentHost: HostIdentity | null;
  lastSyncedAt: string | null;
  /** Layouts the host holds that the local limit keeps off this browser. */
  hiddenRemoteCount: number;
}

export interface WorkspaceSyncDeps {
  remote: WorkspaceSyncRemote;
  storage?: Storage | null;
  now?: () => Date;
  generateId?: (prefix: string) => string;
}

// --- State ------------------------------------------------------------------

export function readSyncState(storage: Storage | null, generateId: (prefix: string) => string = defaultId): WorkspaceSyncState {
  try {
    const raw = storage?.getItem(WORKSPACE_SYNC_STORAGE_KEY);
    if (raw) {
      const parsed = JSON.parse(raw) as Partial<WorkspaceSyncState>;
      if (parsed && parsed.v === 1 && typeof parsed.deviceId === "string") {
        return {
          v: 1,
          deviceId: parsed.deviceId,
          boundInstallationId: typeof parsed.boundInstallationId === "string" ? parsed.boundInstallationId : null,
          boundEnvironment: typeof parsed.boundEnvironment === "string" ? parsed.boundEnvironment : null,
          boundOperator: typeof parsed.boundOperator === "string" ? parsed.boundOperator : null,
          watermark: typeof parsed.watermark === "number" && parsed.watermark >= 0 ? parsed.watermark : 0,
          items: parsed.items && typeof parsed.items === "object" ? parsed.items : {},
          outbox: Array.isArray(parsed.outbox) ? parsed.outbox : [],
          conflicts: Array.isArray(parsed.conflicts) ? parsed.conflicts : [],
          lastSyncedAt: typeof parsed.lastSyncedAt === "string" ? parsed.lastSyncedAt : null
        };
      }
    }
  } catch {
    // An unreadable sync state starts fresh; the layouts themselves are untouched.
  }
  return {
    v: 1,
    deviceId: generateId("device"),
    boundInstallationId: null,
    boundEnvironment: null,
    boundOperator: null,
    watermark: 0,
    items: {},
    outbox: [],
    conflicts: [],
    lastSyncedAt: null
  };
}

function writeSyncState(state: WorkspaceSyncState, storage: Storage | null): void {
  try {
    storage?.setItem(WORKSPACE_SYNC_STORAGE_KEY, JSON.stringify(state));
  } catch {
    // Best effort when browser storage is blocked; the next sync rebuilds from the layouts.
  }
}

// --- Layout <-> item ----------------------------------------------------------

/** The opaque content the host holds for a layout: its envelope token and description. */
export function layoutContent(layout: SavedLayout): string | null {
  const token = encodeLayoutStateToken(layout.state);
  return token ? JSON.stringify({ v: 1, token, description: layout.description }) : null;
}

function itemKey(name: string | null | undefined, content: string | null | undefined, deleted: boolean): string {
  return deleted ? DELETED_KEY : `${name ?? ""}\u0000${content ?? ""}`;
}

/** Rebuild a layout from a host item, or null when the content is not a valid layout. */
export function layoutFromItem(item: PersonalWorkspaceItem): SavedLayout | null {
  if (item.deleted || item.kind !== SAVED_LAYOUT_KIND || !item.name || !item.content) {
    return null;
  }
  try {
    const parsed = JSON.parse(item.content) as { v?: unknown; token?: unknown; description?: unknown };
    if (parsed?.v !== 1 || typeof parsed.token !== "string") {
      return null;
    }
    const state = decodeLayoutStateToken(parsed.token);
    if (!state) {
      return null;
    }
    return {
      id: item.itemId,
      name: item.name.trim().slice(0, MAX_LAYOUT_NAME_LENGTH),
      description: typeof parsed.description === "string"
        ? parsed.description.trim().slice(0, MAX_LAYOUT_DESCRIPTION_LENGTH) || null
        : null,
      source: "user",
      state
    };
  } catch {
    return null;
  }
}

// --- Capture local edits -------------------------------------------------------

/**
 * Diff the local layouts against what the host last acknowledged (and what is already queued) and
 * queue the difference. Works whatever changed the layouts — this switcher, another tab, an import.
 */
export function captureLocalChanges(
  state: WorkspaceSyncState,
  layouts: SavedLayout[],
  generateId: (prefix: string) => string = defaultId,
  deletedIds: ReadonlySet<string> = new Set()
): WorkspaceSyncState {
  const items = { ...state.items };
  const outbox = state.outbox.map((entry) => ({ ...entry }));
  const lastQueuedKey = (itemId: string) => {
    for (let index = outbox.length - 1; index >= 0; index -= 1) {
      if (outbox[index].itemId === itemId) {
        return outbox[index].key;
      }
    }
    return undefined;
  };
  const queue = (itemId: string, deleted: boolean, name: string | null, content: string | null) => {
    const key = itemKey(name, content, deleted);
    const pendingIndex = outbox.findIndex((entry) => entry.itemId === itemId && !entry.attempted);
    const pending = pendingIndex >= 0 ? outbox[pendingIndex] : undefined;
    if (pending && deleted && !state.items[itemId] && !outbox.some((entry) => entry.itemId === itemId && entry.attempted)) {
      // Created and deleted locally before the host ever saw it: nothing to send.
      outbox.splice(pendingIndex, 1);
      return;
    }
    if (pending) {
      // Never sent: safe to fold the newer edit into it.
      Object.assign(pending, { deleted, name, content, key });
      return;
    }
    outbox.push({ changeId: generateId("change"), itemId, deleted, name, content, key, baseRevision: null, attempted: false });
  };

  const localIds = new Set<string>();
  for (const layout of layouts) {
    const content = layoutContent(layout);
    if (!content) {
      continue;
    }
    localIds.add(layout.id);
    const key = itemKey(layout.name, content, false);
    const known = lastQueuedKey(layout.id) ?? state.items[layout.id]?.key;
    if (key !== known) {
      queue(layout.id, false, layout.name, content);
    }
  }

  const tracked = new Set<string>([
    ...Object.entries(state.items).filter(([, item]) => item.held && item.key !== DELETED_KEY).map(([id]) => id),
    ...outbox.filter((entry) => !entry.deleted).map((entry) => entry.itemId)
  ]);
  for (const itemId of tracked) {
    if (localIds.has(itemId) || lastQueuedKey(itemId) === DELETED_KEY) {
      continue;
    }
    if (deletedIds.has(itemId)) {
      queue(itemId, true, null, null);
    } else if (items[itemId]) {
      // Gone from this browser without a deliberate delete (the local layout limit evicted it):
      // the host keeps it; it is only hidden here.
      items[itemId] = { ...items[itemId], held: false };
    }
  }

  // Drop never-sent entries that now describe exactly what the host already holds.
  const compacted = outbox.filter((entry) => entry.attempted || entry.key !== items[entry.itemId]?.key);
  return { ...state, items, outbox: compacted };
}

// --- Sync ---------------------------------------------------------------------

type LayoutOp = { type: "place"; layout: SavedLayout } | { type: "remove"; id: string };

interface SyncContext {
  state: WorkspaceSyncState;
  layouts: SavedLayout[];
  /** Layout changes this pass made, re-applied over a fresh read at each checkpoint. */
  ops: LayoutOp[];
  storage: Storage | null;
  generateId: (prefix: string) => string;
}

function applyOps(layouts: SavedLayout[], ops: LayoutOp[]): SavedLayout[] {
  let next = layouts;
  for (const op of ops) {
    if (op.type === "remove") {
      next = next.filter((entry) => entry.id !== op.id);
    } else if (next.some((entry) => entry.id === op.layout.id)) {
      next = next.map((entry) => (entry.id === op.layout.id ? op.layout : entry));
    } else {
      next = [...next, op.layout];
    }
  }
  return next;
}

/**
 * Checkpoint. The layouts are re-read and only this pass's own changes are applied on top, so a
 * layout saved or deleted while the pass awaited the host (this tab or another) is never
 * overwritten by the pass's older copy.
 */
function persist(context: SyncContext): void {
  if (context.ops.length > 0) {
    context.layouts = applyOps(readUserLayouts(context.storage), context.ops);
    context.ops = [];
    writeUserLayouts(context.layouts, context.storage);
  }
  writeSyncState(context.state, context.storage);
}

function placeLayout(context: SyncContext, layout: SavedLayout): boolean {
  const index = context.layouts.findIndex((entry) => entry.id === layout.id);
  if (index < 0 && context.layouts.length >= MAX_SAVED_LAYOUTS) {
    return false;
  }
  context.layouts = applyOps(context.layouts, [{ type: "place", layout }]);
  context.ops.push({ type: "place", layout });
  return true;
}

function removeLayout(context: SyncContext, itemId: string): void {
  context.layouts = context.layouts.filter((entry) => entry.id !== itemId);
  context.ops.push({ type: "remove", id: itemId });
}

function acknowledge(context: SyncContext, item: PersonalWorkspaceItem): void {
  const items = { ...context.state.items };
  if (item.deleted) {
    delete items[item.itemId];
    removeLayout(context, item.itemId);
  } else {
    const layout = layoutFromItem(item);
    const held = layout ? placeLayout(context, layout) : false;
    // Record the version as this build represents it. A build that drops a field it does not know
    // must not see its own rebuild as a local edit and push the narrower layout over the host's.
    const content = layout ? layoutContent(layout) : null;
    items[item.itemId] = {
      revision: item.revision,
      key: layout && content ? itemKey(layout.name, content, false) : itemKey(item.name, item.content, false),
      held
    };
  }
  context.state = { ...context.state, items };
}

function addNotice(context: SyncContext, notice: ConflictNotice): void {
  context.state = { ...context.state, conflicts: [notice, ...context.state.conflicts].slice(0, MAX_CONFLICT_NOTICES) };
}

type PushResult = "done" | "offline" | "host-changed" | "unavailable";

async function push(context: SyncContext, remote: WorkspaceSyncRemote): Promise<PushResult> {
  while (context.state.outbox.length > 0) {
    const entry = { ...context.state.outbox[0] };
    if (!entry.attempted) {
      // Fix the base revision and persist before sending, so a retry is byte-for-byte the same change.
      entry.baseRevision = context.state.items[entry.itemId]?.revision ?? 0;
      entry.attempted = true;
      context.state = { ...context.state, outbox: [entry, ...context.state.outbox.slice(1)] };
      writeSyncState(context.state, context.storage);
    }

    let result: PersonalWorkspaceChangeResult;
    try {
      result = await remote.put(entry.itemId, {
        changeId: entry.changeId,
        kind: SAVED_LAYOUT_KIND,
        baseRevision: entry.baseRevision,
        deleted: entry.deleted,
        name: entry.name,
        content: entry.content,
        deviceId: context.state.deviceId,
        expectedInstallationId: context.state.boundInstallationId ?? ""
      });
    } catch (error) {
      const status = httpStatus(error);
      if (status === 400) {
        // The host will never accept this change; drop it rather than retry forever, and say so.
        context.state = { ...context.state, outbox: context.state.outbox.slice(1) };
        addNotice(context, { itemId: entry.itemId, name: entry.name ?? entry.itemId, copyId: null, kind: "rejected" });
        writeSyncState(context.state, context.storage);
        continue;
      }
      // Unknown outcome (network, host restart, lost response): keep the entry; the retry is idempotent.
      return status === 401 || status === 403 || status === 501 ? "unavailable" : "offline";
    }

    if (result.outcome === "wrong-installation") {
      return "host-changed";
    }

    context.state = { ...context.state, outbox: context.state.outbox.slice(1) };
    if (result.outcome === "conflict") {
      resolveConflict(context, entry, result.item ?? null);
    } else if (result.item) {
      acknowledge(context, result.item);
    } else {
      // Deleting something the host never held.
      const items = { ...context.state.items };
      delete items[entry.itemId];
      context.state = { ...context.state, items };
    }
    // Checkpoint: the host has durably accepted (or refused) this change.
    persist(context);
  }
  return "done";
}

/**
 * The host refused a change because the layout moved on. Its version takes the slot; this browser's
 * version is kept as a separate "(conflict copy)" layout so nothing is lost and nothing is
 * overwritten. The copy is an ordinary new layout and syncs like one.
 */
function resolveConflict(context: SyncContext, entry: OutboxEntry, current: PersonalWorkspaceItem | null): void {
  const localVersion = context.layouts.find((layout) => layout.id === entry.itemId) ?? null;
  if (current) {
    acknowledge(context, current);
  }

  if (entry.deleted) {
    // Deleted here, edited elsewhere: the edit wins the slot and nothing is deleted.
    addNotice(context, {
      itemId: entry.itemId,
      name: current?.name ?? entry.itemId,
      copyId: null,
      kind: "edited-elsewhere-after-local-delete"
    });
    return;
  }

  const source = localVersion
    ?? (entry.content ? layoutFromItem({
      itemId: entry.itemId,
      kind: SAVED_LAYOUT_KIND,
      revision: 0,
      deleted: false,
      name: entry.name,
      content: entry.content,
      contentSha256: "",
      updatedAt: ""
    }) : null);
  let copyId: string | null = null;
  if (source) {
    const name = `${source.name.slice(0, MAX_LAYOUT_NAME_LENGTH - CONFLICT_COPY_SUFFIX.length)}${CONFLICT_COPY_SUFFIX}`;
    const copy: SavedLayout = { ...source, id: context.generateId("layout"), name };
    if (!placeLayout(context, copy) && current && !current.deleted) {
      // At the local layout limit: this browser keeps its own version (as the copy) in the slot, and
      // the host's version stays on the host, hidden here. Neither version is lost.
      removeLayout(context, entry.itemId);
      const known = context.state.items[entry.itemId];
      if (known) {
        context.state = { ...context.state, items: { ...context.state.items, [entry.itemId]: { ...known, held: false } } };
      }
      placeLayout(context, copy);
    }
    if (context.layouts.some((layout) => layout.id === copy.id)) {
      copyId = copy.id;
    }
  }
  addNotice(context, {
    itemId: entry.itemId,
    name: entry.name ?? entry.itemId,
    copyId,
    kind: current?.deleted ? "deleted-elsewhere" : "edited-elsewhere"
  });
}

async function pull(context: SyncContext, remote: WorkspaceSyncRemote): Promise<PushResult> {
  let snapshot: PersonalWorkspaceSnapshot;
  try {
    snapshot = await remote.list(context.state.watermark);
  } catch (error) {
    const status = httpStatus(error);
    return status === 401 || status === 403 || status === 501 ? "unavailable" : "offline";
  }
  if (snapshot.installationId !== context.state.boundInstallationId) {
    return "host-changed";
  }

  const pendingIds = new Set(context.state.outbox.map((entry) => entry.itemId));
  const seen = new Set<string>();
  for (const item of [...snapshot.items].sort((left, right) => left.revision - right.revision)) {
    seen.add(item.itemId);
    if (item.kind !== SAVED_LAYOUT_KIND || pendingIds.has(item.itemId)) {
      // A pending local change for this item resolves through the revision check on push.
      continue;
    }
    if (!item.deleted && !layoutFromItem(item)) {
      continue;
    }
    acknowledge(context, item);
  }

  const fullSnapshot = snapshot.since === 0 && context.state.watermark > 0;
  if (fullSnapshot) {
    // The host pruned tombstones past this browser's watermark: anything it no longer lists is gone.
    const items = { ...context.state.items };
    for (const itemId of Object.keys(items)) {
      if (!seen.has(itemId) && !pendingIds.has(itemId)) {
        delete items[itemId];
        removeLayout(context, itemId);
      }
    }
    context.state = { ...context.state, items };
  }

  // Checkpoint: advance the watermark only together with the layouts it describes.
  context.state = { ...context.state, watermark: Math.max(snapshot.watermark, 0) };
  persist(context);
  return "done";
}

/** Queue local edits and deliberate deletions; a deletion is forgotten only once it is queued. */
function captureNow(context: SyncContext): void {
  const deletions = readLayoutDeletions(context.storage);
  context.state = captureLocalChanges(context.state, context.layouts, context.generateId, new Set(deletions));
  writeSyncState(context.state, context.storage);
  clearLayoutDeletions(deletions, context.storage);
}

/**
 * One sync pass: confirm the host, queue local edits, push them, pull remote changes, then push any
 * conflict copies the pass created. Never throws; the returned status says what happened.
 */
export function syncSavedLayouts(deps: WorkspaceSyncDeps): Promise<WorkspaceSyncStatus> {
  return withCrossTabLock(() => syncSavedLayoutsLocked(deps));
}

/** Serialise sync passes across tabs of this browser where the Web Locks API exists. */
function withCrossTabLock<T>(run: () => Promise<T>): Promise<T> {
  type LockManagerLike = { request?: (name: string, callback: () => Promise<unknown>) => Promise<unknown> };
  const locks = typeof navigator !== "undefined"
    ? (navigator as unknown as { locks?: LockManagerLike }).locks
    : undefined;
  return typeof locks?.request === "function"
    ? (locks.request("meridian-workspace-sync", run) as Promise<T>)
    : run();
}

async function syncSavedLayoutsLocked(deps: WorkspaceSyncDeps): Promise<WorkspaceSyncStatus> {
  const storage = deps.storage === undefined ? safeLocalStorage() : deps.storage;
  const generateId = deps.generateId ?? defaultId;
  const now = deps.now ?? (() => new Date());
  const context: SyncContext = {
    state: readSyncState(storage, generateId),
    layouts: readUserLayouts(storage),
    ops: [],
    storage,
    generateId
  };
  captureNow(context);

  let host: HostIdentity;
  try {
    host = await deps.remote.getHostIdentity();
  } catch (error) {
    const status = httpStatus(error);
    return buildStatus(context.state, status === 401 || status === 403 || status === 501 ? "unavailable" : "offline", null);
  }
  if (host.workspaceSyncProtocolVersion !== SUPPORTED_SYNC_PROTOCOL_VERSION) {
    return buildStatus(context.state, "unsupported-host", host);
  }
  if (context.state.boundInstallationId === null) {
    context.state = {
      ...context.state,
      boundInstallationId: host.installationId,
      boundEnvironment: host.environmentClassification,
      boundOperator: host.operatorWorkspaceFingerprint ?? null
    };
    writeSyncState(context.state, storage);
  } else if (
    context.state.boundInstallationId !== host.installationId
    // A reclassified host (or a copy answering at the same data-root path under another
    // classification) is treated as a different host until the operator confirms it.
    || (context.state.boundEnvironment !== null && context.state.boundEnvironment !== host.environmentClassification)
  ) {
    return buildStatus(context.state, "host-changed", host);
  } else if (
    context.state.boundOperator !== null
    && (host.operatorWorkspaceFingerprint ?? null) !== context.state.boundOperator
  ) {
    return buildStatus(context.state, "other-operator", host);
  } else if (context.state.boundOperator === null && host.operatorWorkspaceFingerprint) {
    context.state = { ...context.state, boundOperator: host.operatorWorkspaceFingerprint };
  }

  for (const step of [push, pull] as const) {
    const outcome = await step(context, deps.remote);
    if (outcome !== "done") {
      return buildStatus(context.state, outcome, outcome === "host-changed" ? host : null);
    }
  }

  persist(context);
  captureNow(context);
  const second = await push(context, deps.remote);
  if (second !== "done") {
    return buildStatus(context.state, second, second === "host-changed" ? host : null);
  }

  context.state = { ...context.state, lastSyncedAt: now().toISOString() };
  writeSyncState(context.state, storage);
  return buildStatus(context.state, context.state.outbox.length > 0 ? "pending" : "synced", null);
}

/**
 * The operator chose to use a different installation for these layouts. Everything local is offered
 * to the new host as new changes; anything the new host already holds under the same id comes back
 * as a conflict and is kept as a copy. Nothing is deleted on either side.
 */
export function rebindToHost(
  host: HostIdentity,
  storage: Storage | null = safeLocalStorage(),
  generateId: (prefix: string) => string = defaultId
): void {
  const state = readSyncState(storage, generateId);
  writeSyncState({
    ...state,
    boundInstallationId: host.installationId,
    boundEnvironment: host.environmentClassification,
    boundOperator: host.operatorWorkspaceFingerprint ?? null,
    watermark: 0,
    items: {},
    outbox: [],
    lastSyncedAt: null
  }, storage);
}

export function dismissConflictNotices(storage: Storage | null = safeLocalStorage()): void {
  const state = readSyncState(storage);
  writeSyncState({ ...state, conflicts: [] }, storage);
}

/** Current status from local state alone (no host call), e.g. for first render. */
export function readLocalSyncStatus(storage: Storage | null = safeLocalStorage()): WorkspaceSyncStatus {
  const state = readSyncState(storage);
  return buildStatus(state, state.outbox.length > 0 ? "pending" : state.lastSyncedAt ? "synced" : "offline", null);
}

function buildStatus(state: WorkspaceSyncState, mode: WorkspaceSyncMode, currentHost: HostIdentity | null): WorkspaceSyncStatus {
  return {
    mode,
    pendingCount: state.outbox.length,
    conflicts: state.conflicts,
    boundInstallationId: state.boundInstallationId,
    boundEnvironment: state.boundEnvironment,
    currentHost: mode === "host-changed" || mode === "other-operator" || mode === "unsupported-host" ? currentHost : null,
    lastSyncedAt: state.lastSyncedAt,
    hiddenRemoteCount: Object.values(state.items).filter((item) => !item.held && item.key !== DELETED_KEY).length
  };
}

/** Plain-language summary of a sync status for the layout switcher. */
export function describeSyncStatus(status: WorkspaceSyncStatus): string {
  const host = status.boundEnvironment ? `${status.boundEnvironment} host` : "host";
  switch (status.mode) {
    case "synced":
      return status.hiddenRemoteCount > 0
        ? `Synced with your ${host}. ${status.hiddenRemoteCount} more saved on the host than this browser keeps.`
        : `Synced with your ${host}.`;
    case "pending":
      return `${status.pendingCount} change${status.pendingCount === 1 ? "" : "s"} saved here, waiting to sync with your ${host}.`;
    case "offline":
      return status.pendingCount > 0
        ? `Host unreachable. ${status.pendingCount} change${status.pendingCount === 1 ? "" : "s"} saved on this browser will sync when it returns.`
        : "Host unreachable. Layouts are saved on this browser.";
    case "host-changed":
      return `This host is a different installation (${status.currentHost?.environmentClassification ?? "unclassified"}) from the one these layouts sync with. Nothing was sent.`;
    case "other-operator":
      return "A different operator is signed in from the one these layouts sync for. Nothing was sent or received.";
    case "unsupported-host":
      return "This host speaks a different workspace sync version. Layouts stay on this browser.";
    case "unavailable":
      return "Layout sync is not available on this host. Layouts stay on this browser.";
  }
}

function httpStatus(error: unknown): number | null {
  if (typeof error === "object" && error !== null && "status" in error && typeof (error as { status: unknown }).status === "number") {
    return (error as { status: number }).status;
  }
  return null;
}

function safeLocalStorage(): Storage | null {
  try {
    return typeof window !== "undefined" ? window.localStorage : null;
  } catch {
    return null;
  }
}

function defaultId(prefix: string): string {
  const cryptoRef = typeof globalThis !== "undefined" ? globalThis.crypto : undefined;
  if (cryptoRef?.randomUUID) {
    return `${prefix}-${cryptoRef.randomUUID()}`;
  }
  return `${prefix}-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 12)}`;
}
