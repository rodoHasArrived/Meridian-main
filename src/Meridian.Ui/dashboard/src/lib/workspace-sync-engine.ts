// The revision-checked exchange behind every kind of personal workspace item the browser keeps
// (saved layouts, strategy drafts). A collection says how its items are read and stored here; the
// engine owns the protocol. Personal workspace items are the operator's own presentation and
// drafting context, never financial records. See docs/adr/037-local-first-personal-workspace-authority.md.
//
// - Local first. Every edit lands in browser storage immediately; the host is reached opportunistically.
// - Outbox. An entry is marked attempted, with its base revision fixed, and persisted *before* it is
//   sent, so a retry after a crash or a lost acknowledgment resends the identical change.
// - Checkpoints. An entry leaves the outbox only after the host answered; the pull watermark
//   advances only after the pulled items were stored here.
// - Fresh reads. The host is awaited between steps and the operator can keep editing meanwhile, so
//   every answer is settled against what is stored *now*, never against a copy read earlier.
// - Conflicts. A refused change is never retried blindly and never overwrites: the host's version
//   takes the slot and this browser's version becomes a separate "(conflict copy)" item.
// - Host binding. Items sync with one installation, one declared classification and one operator.
import type {
  HostIdentity,
  PersonalWorkspaceChangeRequest,
  PersonalWorkspaceChangeResult,
  PersonalWorkspaceItem,
  PersonalWorkspaceSnapshot
} from "@/types/local-first-workspace";

export const SUPPORTED_SYNC_PROTOCOL_VERSION = 1;
export const CONFLICT_COPY_SUFFIX = " (conflict copy)";
const MAX_CONFLICT_NOTICES = 20;
const MAX_ITEM_NAME_LENGTH = 80;
const DELETED_KEY = "\u0000deleted";

export interface WorkspaceSyncRemote {
  getHostIdentity(): Promise<HostIdentity>;
  list(since: number): Promise<PersonalWorkspaceSnapshot>;
  put(itemId: string, change: PersonalWorkspaceChangeRequest): Promise<PersonalWorkspaceChangeResult>;
}

/** One item as the engine sees it: `name` and `content` are exactly what the host holds. */
export interface SyncRecord {
  id: string;
  name: string;
  content: string;
  /** Collection-private data that never leaves this browser; carried onto a conflict copy. */
  local?: unknown;
}

/** `full`: every local slot is in use. `failed`: unreadable content, or the browser refused to store it. */
export type PlaceResult = "kept" | "full" | "failed";

/** How one kind of item is stored on this browser. Every call reads or writes storage directly. */
export interface WorkspaceCollection {
  kind: string;
  stateKey: string;
  read(): SyncRecord[];
  /** Inserts or replaces an item, and says truthfully whether it is now stored. */
  place(record: SyncRecord): PlaceResult;
  /** True while another item fits, so versions the limit kept away can be fetched again. */
  hasRoom(): boolean;
  /** Removes an item because the host says so. Not recorded as the operator's own deletion. */
  remove(id: string): void;
  /** A host item as this build represents it, or null when the content is not readable. */
  parse(item: PersonalWorkspaceItem): SyncRecord | null;
  /** Ids the operator deliberately deleted and that are not queued yet. */
  readDeletions(): string[];
  clearDeletions(ids: string[]): void;
  /** Prefix for the id of a conflict copy. */
  idPrefix: string;
}

interface KnownItem {
  /** Host revision this browser last acknowledged for the item. */
  revision: number;
  /** Name and content (or the deletion marker) of that revision. */
  key: string;
  /** False when the host holds it but the local limit kept it off this browser. */
  held: boolean;
  /** Written by a build whose content this one cannot read; fetching it again would not help. */
  unreadable?: boolean;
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
  /** Id of the item holding this browser's version, when one was kept. */
  copyId: string | null;
  kind: "edited-elsewhere" | "deleted-elsewhere" | "edited-elsewhere-after-local-delete" | "rejected";
}

export interface WorkspaceSyncState {
  v: 1;
  deviceId: string;
  boundInstallationId: string | null;
  boundEnvironment: string | null;
  /** The signed-in operator's workspace fingerprint these items sync for. */
  boundOperator: string | null;
  watermark: number;
  items: Record<string, KnownItem>;
  outbox: OutboxEntry[];
  conflicts: ConflictNotice[];
  /** Versions the host refused, by item. Not sent again until they change or a place frees up. */
  rejected: Record<string, string>;
  lastSyncedAt: string | null;
}

export type WorkspaceSyncMode =
  | "synced"
  | "pending"
  | "offline"
  | "host-changed"
  | "other-operator"
  | "unsupported-host"
  | "signed-out"
  | "unavailable"
  /** This browser cannot record the exchange, so nothing is exchanged. */
  | "storage-full";

export interface WorkspaceSyncStatus {
  mode: WorkspaceSyncMode;
  pendingCount: number;
  conflicts: ConflictNotice[];
  boundInstallationId: string | null;
  boundEnvironment: string | null;
  /** Set when the reachable host is a different installation from the bound one. */
  currentHost: HostIdentity | null;
  lastSyncedAt: string | null;
  /** Items the host holds that the local limit keeps off this browser. */
  hiddenRemoteCount: number;
  /** Items here that the host refused, so no other device can see them. */
  refusedCount: number;
}

export type GenerateId = (prefix: string) => string;

export interface CollectionSyncDeps {
  remote: WorkspaceSyncRemote;
  storage: Storage | null;
  now?: () => Date;
  generateId?: GenerateId;
  /** Asked before this browser is bound to a host: are these items the signed-in operator's own? */
  confirmOperator?: () => Promise<boolean>;
}

// --- State ------------------------------------------------------------------

export function readCollectionState(stateKey: string, storage: Storage | null, generateId: GenerateId = defaultId): WorkspaceSyncState {
  try {
    const raw = storage?.getItem(stateKey);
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
          rejected: parsed.rejected && typeof parsed.rejected === "object" ? parsed.rejected : {},
          lastSyncedAt: typeof parsed.lastSyncedAt === "string" ? parsed.lastSyncedAt : null
        };
      }
    }
  } catch {
    // An unreadable sync state starts fresh; the items themselves are untouched.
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
    rejected: {},
    lastSyncedAt: null
  };
}

function writeState(stateKey: string, state: WorkspaceSyncState, storage: Storage | null): boolean {
  if (!storage) return false;
  try {
    storage.setItem(stateKey, JSON.stringify(state));
    return true;
  } catch {
    return false;
  }
}

/**
 * The operator chose to use a different installation for these items. Everything local is offered to
 * the new host as new changes; anything it already holds under the same id comes back as a conflict
 * and is kept as a copy. Nothing is deleted on either side.
 */
export function rebindCollection(stateKey: string, host: HostIdentity, storage: Storage | null, generateId: GenerateId = defaultId): void {
  writeState(stateKey, {
    ...readCollectionState(stateKey, storage, generateId),
    boundInstallationId: host.installationId,
    boundEnvironment: host.environmentClassification,
    boundOperator: host.operatorWorkspaceFingerprint ?? null,
    watermark: 0,
    items: {},
    outbox: [],
    rejected: {},
    lastSyncedAt: null
  }, storage);
}

export function dismissCollectionConflicts(stateKey: string, storage: Storage | null): void {
  writeState(stateKey, { ...readCollectionState(stateKey, storage), conflicts: [] }, storage);
}

function itemKey(name: string | null | undefined, content: string | null | undefined): string {
  return `${name ?? ""}\u0000${content ?? ""}`;
}

function recordKey(record: SyncRecord): string {
  return itemKey(record.name, record.content);
}

// --- Capture local edits -------------------------------------------------------

/**
 * Diff the local items against what the host last acknowledged (and what is already queued) and
 * queue the difference. Works whatever changed them: this screen, another tab, an import.
 */
function captureLocalChanges(
  state: WorkspaceSyncState,
  records: SyncRecord[],
  generateId: GenerateId,
  deletedIds: ReadonlySet<string>
): WorkspaceSyncState {
  const items = { ...state.items };
  const outbox = state.outbox.map((entry) => ({ ...entry }));
  const lastQueuedKey = (itemId: string) => outbox.filter((entry) => entry.itemId === itemId).at(-1)?.key;
  const queue = (itemId: string, deleted: boolean, name: string | null, content: string | null) => {
    const key = deleted ? DELETED_KEY : itemKey(name, content);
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
  const rejected: Record<string, string> = {};
  for (const record of records) {
    localIds.add(record.id);
    if (state.rejected[record.id] === recordKey(record) && state.items[record.id]?.key !== recordKey(record)) {
      // Still the refused version. Once it changes, or matches the host again, the refusal is over.
      rejected[record.id] = recordKey(record);
      continue;
    }
    const known = lastQueuedKey(record.id) ?? state.items[record.id]?.key;
    if (recordKey(record) !== known) {
      queue(record.id, false, record.name, record.content);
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
      // Gone from this browser without a deliberate delete (the local limit evicted it): the host
      // keeps it; it is only hidden here.
      items[itemId] = { ...items[itemId], held: false };
    }
  }

  // Drop never-sent entries that now describe exactly what the host already holds.
  const compacted = outbox.filter((entry) => entry.attempted || entry.key !== items[entry.itemId]?.key);
  // Deletions first: each frees a place that a new item may need.
  const rank = (entry: OutboxEntry) => (entry.attempted ? 0 : entry.deleted ? 1 : 2);
  return { ...state, items, rejected, outbox: compacted.sort((left, right) => rank(left) - rank(right)) };
}

// --- Sync ---------------------------------------------------------------------

type StepResult = "done" | "offline" | "host-changed" | "other-operator" | "signed-out" | "unavailable" | "storage-full";

/**
 * One sync pass: confirm the host, queue local edits, push them, pull remote changes, then push
 * whatever the pass itself created or found edited meanwhile. Never throws; the returned status
 * says what happened.
 */
export function syncCollection(collection: WorkspaceCollection, deps: CollectionSyncDeps): Promise<WorkspaceSyncStatus> {
  return withCrossTabLock(collection.stateKey, () => new SyncPass(collection, deps).run());
}

/** Serialise sync passes across tabs of this browser where the Web Locks API exists. */
function withCrossTabLock<T>(stateKey: string, run: () => Promise<T>): Promise<T> {
  type LockManagerLike = { request?: (name: string, callback: () => Promise<unknown>) => Promise<unknown> };
  const locks = typeof navigator !== "undefined"
    ? (navigator as unknown as { locks?: LockManagerLike }).locks
    : undefined;
  return typeof locks?.request === "function"
    ? (locks.request(`meridian-workspace-sync:${stateKey}`, run) as Promise<T>)
    : run();
}

class SyncPass {
  private state: WorkspaceSyncState;
  private readonly generateId: GenerateId;
  private readonly now: () => Date;
  /** Changes refused once in this pass and not settled since. */
  private readonly refusedOnce = new Set<string>();

  constructor(private readonly collection: WorkspaceCollection, private readonly deps: CollectionSyncDeps) {
    this.generateId = deps.generateId ?? defaultId;
    this.now = deps.now ?? (() => new Date());
    this.state = readCollectionState(collection.stateKey, deps.storage, this.generateId);
  }

  async run(): Promise<WorkspaceSyncStatus> {
    if (!this.capture()) {
      return buildStatus(this.state, "storage-full", null);
    }

    let host: HostIdentity;
    try {
      host = await this.deps.remote.getHostIdentity();
    } catch (error) {
      return buildStatus(this.state, failureMode(error), null);
    }
    const refusal = await this.bind(host);
    if (refusal) {
      return buildStatus(this.state, refusal, host);
    }

    for (const step of [() => this.push(), () => this.pull(), async () => (this.capture() ? this.push() : "storage-full" as const)]) {
      const outcome = await step();
      if (outcome !== "done") {
        return buildStatus(this.state, outcome, outcome === "host-changed" || outcome === "other-operator" ? host : null);
      }
    }

    this.update({ lastSyncedAt: this.now().toISOString() });
    return buildStatus(this.state, this.state.outbox.length > 0 || this.refusedOnce.size > 0 ? "pending" : "synced", null);
  }

  /** False when the browser refused to record it. What is not recorded must not be sent or forgotten. */
  private update(patch: Partial<WorkspaceSyncState>): boolean {
    this.state = { ...this.state, ...patch };
    return writeState(this.collection.stateKey, this.state, this.deps.storage);
  }

  private setKnown(itemId: string, known: KnownItem | null): void {
    const items = { ...this.state.items };
    if (known) {
      items[itemId] = known;
    } else {
      delete items[itemId];
    }
    this.state = { ...this.state, items };
  }

  /** Queue local edits and deliberate deletions; a deletion is forgotten only once it is queued. */
  private capture(): boolean {
    const deletions = this.collection.readDeletions();
    this.state = captureLocalChanges(this.state, this.collection.read(), this.generateId, new Set(deletions));
    if (!this.update({})) {
      return false;
    }
    this.collection.clearDeletions(deletions);
    return true;
  }

  /** Binds an unbound browser to this host; otherwise says why nothing may be exchanged with it. */
  private async bind(host: HostIdentity): Promise<WorkspaceSyncMode | null> {
    const { boundInstallationId, boundEnvironment, boundOperator } = this.state;
    const operator = host.operatorWorkspaceFingerprint ?? null;
    if (host.workspaceSyncProtocolVersion !== SUPPORTED_SYNC_PROTOCOL_VERSION) {
      return "unsupported-host";
    }
    if (boundInstallationId === null) {
      try {
        if (this.deps.confirmOperator && !(await this.deps.confirmOperator())) {
          return "other-operator";
        }
      } catch (error) {
        return failureMode(error);
      }
      return this.update({ boundInstallationId: host.installationId, boundEnvironment: host.environmentClassification, boundOperator: operator })
        ? null
        : "storage-full";
    }
    // A reclassified host (or a copy answering at the same data-root path under another
    // classification) is treated as a different host until the operator confirms it.
    if (boundInstallationId !== host.installationId || (boundEnvironment !== null && boundEnvironment !== host.environmentClassification)) {
      return "host-changed";
    }
    if (boundOperator !== null && operator !== boundOperator) {
      return "other-operator";
    }
    if (boundOperator === null && operator) {
      this.update({ boundOperator: operator });
    }
    return null;
  }

  private async push(): Promise<StepResult> {
    while (this.state.outbox.length > 0) {
      const entry = { ...this.state.outbox[0] };
      if (!entry.attempted) {
        // Fix the base revision and persist before sending, so a retry is byte-for-byte the same change.
        entry.baseRevision = this.state.items[entry.itemId]?.revision ?? 0;
        entry.attempted = true;
        if (!this.update({ outbox: [entry, ...this.state.outbox.slice(1)] })) {
          return "storage-full";
        }
      }

      let result: PersonalWorkspaceChangeResult;
      try {
        result = await this.deps.remote.put(entry.itemId, {
          changeId: entry.changeId,
          kind: this.collection.kind,
          baseRevision: entry.baseRevision,
          deleted: entry.deleted,
          name: entry.name,
          content: entry.content,
          deviceId: this.state.deviceId,
          expectedInstallationId: this.state.boundInstallationId ?? "",
          expectedOperatorFingerprint: this.state.boundOperator
        });
      } catch (error) {
        if (httpStatus(error) === 400) {
          // Either the content is unacceptable, or another tab already used this change id for other
          // content. The next capture sends it once more under a new id; a second refusal is final.
          const final = this.refusedOnce.delete(entry.itemId) || entry.deleted;
          if (final) {
            this.addNotice({ itemId: entry.itemId, name: entry.name ?? entry.itemId, copyId: null, kind: "rejected" });
          } else {
            this.refusedOnce.add(entry.itemId);
          }
          this.update({
            outbox: this.state.outbox.slice(1),
            rejected: !final || entry.deleted ? this.state.rejected : { ...this.state.rejected, [entry.itemId]: entry.key }
          });
          continue;
        }
        // Unknown outcome (network, host restart, lost response): keep the entry; the retry is idempotent.
        return failureMode(error);
      }

      if (result.outcome === "wrong-installation") {
        return "host-changed";
      }
      if (result.outcome === "wrong-operator") {
        return "other-operator";
      }
      if (result.outcome === "conflict") {
        this.refusedOnce.delete(entry.itemId);
        this.resolveConflict(entry, result.item ?? null);
      } else {
        this.settleAccepted(entry, result.item ?? null);
        this.clearRejection(entry);
      }
      // Checkpoint: the host has durably accepted (or refused) this change.
      this.update({ outbox: this.state.outbox.filter((queued) => queued.changeId !== entry.changeId) });
    }
    return "done";
  }

  /** The host accepted this change, now or on an earlier attempt whose answer was lost. */
  private settleAccepted(entry: OutboxEntry, item: PersonalWorkspaceItem | null): void {
    if (!item || (item.deleted && entry.deleted)) {
      this.setKnown(entry.itemId, null);
      return;
    }
    const itemIs = item.deleted ? DELETED_KEY : this.canonicalKey(item);
    if (itemIs === entry.key || (!item.deleted && itemKey(item.name, item.content) === entry.key)) {
      // The stored item is this change. Anything typed since stays and is queued by the next capture.
      this.setKnown(entry.itemId, { revision: item.revision, key: entry.key, held: true });
      return;
    }

    // Accepted earlier, and another device has changed the item since.
    const local = this.find(entry.itemId);
    if (local && recordKey(local) === entry.key) {
      this.accept(item);
    } else {
      // Also edited or deleted here since. Keep the older base so the next push is refused as a
      // conflict and both versions survive, instead of overwriting one nobody here has seen.
      this.setKnown(entry.itemId, { revision: entry.baseRevision ?? 0, key: entry.key, held: true });
    }
  }

  /** An accepted item is no longer refused; a deletion frees a place, so refused items may try again. */
  private clearRejection(entry: OutboxEntry): void {
    this.refusedOnce.delete(entry.itemId);
    const { [entry.itemId]: _accepted, ...others } = this.state.rejected;
    this.state = {
      ...this.state,
      rejected: entry.deleted ? {} : others,
      conflicts: this.state.conflicts.filter((notice) => notice.itemId !== entry.itemId || notice.kind !== "rejected")
    };
  }

  /** The host's version becomes the local one, if this browser can store it. */
  private accept(item: PersonalWorkspaceItem): PlaceResult {
    if (item.deleted) {
      this.setKnown(item.itemId, null);
      this.collection.remove(item.itemId);
      return "kept";
    }
    const record = this.collection.parse(item);
    const placed = record ? this.collection.place(record) : "failed";
    // With an older version still in the slot, claiming to know the new revision would make that
    // older version look like an edit of it, and the next push would overwrite the host's.
    if (placed === "kept" || !this.find(item.itemId)) {
      this.setKnown(item.itemId, { revision: item.revision, key: this.canonicalKey(item), held: placed === "kept", unreadable: record === null });
    }
    return placed;
  }

  /**
   * The version as this build represents it. A build that drops a field it does not know must not
   * see its own rebuild as a local edit and push the narrower item over the host's.
   */
  private canonicalKey(item: PersonalWorkspaceItem): string {
    const record = this.collection.parse(item);
    return record ? recordKey(record) : itemKey(item.name, item.content);
  }

  /**
   * The host refused a change because the item moved on. Its version takes the slot; this browser's
   * newest version is kept as a separate "(conflict copy)" item, which then syncs like any other.
   */
  private resolveConflict(entry: OutboxEntry, current: PersonalWorkspaceItem | null): void {
    // Later edits of the same item build on the refused one. They are already in the local version
    // kept below; sent on their own they would overwrite the version that caused the conflict.
    this.state = {
      ...this.state,
      outbox: this.state.outbox.filter((queued) => queued.itemId !== entry.itemId || queued.changeId === entry.changeId)
    };
    const local = this.find(entry.itemId);
    const deletedHere = !local && (entry.deleted || this.collection.readDeletions().includes(entry.itemId));
    const source = local ?? (deletedHere ? null : { id: entry.itemId, name: entry.name ?? entry.itemId, content: entry.content ?? "" });
    const live = current !== null && !current.deleted;

    if (!source) {
      // Deleted here, edited elsewhere: the edit wins the slot and nothing is deleted.
      this.collection.clearDeletions([entry.itemId]);
      this.takeHostVersion(entry.itemId, current);
      if (live) {
        this.addNotice({ itemId: entry.itemId, name: current.name ?? entry.itemId, copyId: null, kind: "edited-elsewhere-after-local-delete" });
      }
      return;
    }

    // This browser's version moves out of the slot first, so the copy needs no extra room and the
    // older version can never be mistaken for an edit of the host's.
    const base = source.name.endsWith(CONFLICT_COPY_SUFFIX) ? source.name.slice(0, -CONFLICT_COPY_SUFFIX.length) : source.name;
    const copy: SyncRecord = {
      ...source,
      id: this.generateId(this.collection.idPrefix),
      name: `${base.slice(0, MAX_ITEM_NAME_LENGTH - CONFLICT_COPY_SUFFIX.length)}${CONFLICT_COPY_SUFFIX}`
    };
    this.collection.remove(entry.itemId);
    const kept = this.collection.place(copy) === "kept";
    if (kept) {
      this.takeHostVersion(entry.itemId, current);
    } else {
      // Nowhere to put the copy: put this browser's version back and leave the conflict standing.
      this.collection.place(source);
    }
    this.addNotice({
      itemId: entry.itemId,
      name: entry.name ?? source.name,
      copyId: kept ? copy.id : null,
      kind: live ? "edited-elsewhere" : "deleted-elsewhere"
    });
  }

  private takeHostVersion(itemId: string, current: PersonalWorkspaceItem | null): void {
    if (current) {
      this.accept(current);
    } else {
      this.setKnown(itemId, null);
      this.collection.remove(itemId);
    }
  }

  private async pull(): Promise<StepResult> {
    // Versions kept away by the local limit are only listed again from the start.
    const refetchHidden = Object.values(this.state.items).some((item) => !item.held && !item.unreadable) && this.collection.hasRoom();
    let snapshot: PersonalWorkspaceSnapshot;
    try {
      snapshot = await this.deps.remote.list(refetchHidden ? 0 : this.state.watermark);
    } catch (error) {
      return failureMode(error);
    }
    if (snapshot.installationId !== this.state.boundInstallationId) {
      return "host-changed";
    }
    if (snapshot.operatorWorkspaceFingerprint && this.state.boundOperator && snapshot.operatorWorkspaceFingerprint !== this.state.boundOperator) {
      return "other-operator";
    }

    let firstUnstored: number | null = null;
    const seen = new Set<string>();
    for (const item of [...snapshot.items].sort((left, right) => left.revision - right.revision)) {
      seen.add(item.itemId);
      if (item.kind !== this.collection.kind || (!item.deleted && !this.collection.parse(item))) {
        continue;
      }
      const known = this.state.items[item.itemId];
      if ((known?.held && known.revision === item.revision) || this.changedHere(item.itemId)) {
        // Already held, or edited here while the host was answering. The edit still names the
        // revision it started from, so pushing it resolves through the revision check.
        continue;
      }
      if (item.deleted && item.revision > this.state.watermark) {
        this.state = { ...this.state, rejected: {} };
      }
      if (this.accept(item) === "failed") {
        firstUnstored ??= item.revision;
      }
    }

    if (snapshot.since === 0 && this.state.watermark > 0) {
      // The host pruned tombstones past this browser's watermark: anything it no longer lists is gone.
      for (const itemId of Object.keys(this.state.items)) {
        if (!seen.has(itemId) && !this.changedHere(itemId)) {
          this.setKnown(itemId, null);
          this.collection.remove(itemId);
        }
      }
    }

    // Checkpoint: advance the watermark only over items that are stored here.
    const recorded = this.update({ watermark: Math.max(firstUnstored === null ? snapshot.watermark : firstUnstored - 1, 0) });
    return recorded && firstUnstored === null ? "done" : "storage-full";
  }

  private find(itemId: string): SyncRecord | null {
    return this.collection.read().find((record) => record.id === itemId) ?? null;
  }

  /** True when this browser holds an edit or deletion of the item that the host has not settled. */
  private changedHere(itemId: string): boolean {
    if (this.state.outbox.some((entry) => entry.itemId === itemId) || this.collection.readDeletions().includes(itemId)) {
      return true;
    }
    const local = this.find(itemId);
    return local !== null && recordKey(local) !== this.state.items[itemId]?.key;
  }

  private addNotice(notice: ConflictNotice): void {
    // One notice per item and kind: a change the host keeps rejecting is reported once, not per pass.
    const others = this.state.conflicts.filter((entry) => entry.itemId !== notice.itemId || entry.kind !== notice.kind);
    this.state = { ...this.state, conflicts: [notice, ...others].slice(0, MAX_CONFLICT_NOTICES) };
  }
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
    hiddenRemoteCount: Object.values(state.items).filter((item) => !item.held && item.key !== DELETED_KEY).length,
    refusedCount: Object.keys(state.rejected).length
  };
}

function failureMode(error: unknown): "signed-out" | "unavailable" | "offline" {
  const status = httpStatus(error);
  return status === 401 || status === 403 ? "signed-out" : status === 501 ? "unavailable" : "offline";
}

function httpStatus(error: unknown): number | null {
  if (typeof error === "object" && error !== null && "status" in error && typeof (error as { status: unknown }).status === "number") {
    return (error as { status: number }).status;
  }
  return null;
}

export function browserLocalStorage(): Storage | null {
  try {
    return typeof window !== "undefined" ? window.localStorage : null;
  } catch {
    return null;
  }
}

export function defaultId(prefix: string): string {
  const cryptoRef = typeof globalThis !== "undefined" ? globalThis.crypto : undefined;
  if (cryptoRef?.randomUUID) {
    return `${prefix}-${cryptoRef.randomUUID()}`;
  }
  return `${prefix}-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 12)}`;
}
