import type { WorkspaceSyncRemote } from "@/lib/workspace-sync-engine";
import type {
  HostIdentity,
  PersonalWorkspaceChangeRequest,
  PersonalWorkspaceChangeResult,
  PersonalWorkspaceItem
} from "@/types/local-first-workspace";

// Deterministic synthetic host following the personal-workspace contract of
// FilePersonalWorkspaceStore: host-assigned revisions, revision-checked changes, recorded change
// ids, content convergence, tombstones and installation binding. No clocks, no sleeps.
export class SyntheticHost implements WorkspaceSyncRemote {
  online = true;
  /** Accept the next N puts, then drop each acknowledgment (the change is applied). */
  dropAcknowledgments = 0;
  /** Fail (unreachable) after this many more accepted puts. */
  interruptAfter: number | null = null;
  revision = 0;
  items = new Map<string, PersonalWorkspaceItem>();
  changes = new Map<string, { itemId: string }>();
  putCalls = 0;
  listCalls = 0;
  protocol = 1;
  /** Runs while a request is in flight, e.g. to edit locally before the answer arrives. */
  beforePut: (() => void) | null = null;
  beforeList: (() => void) | null = null;

  constructor(public installationId = "inst-desk-research", public environment = "research") {}

  async getHostIdentity(): Promise<HostIdentity> {
    this.ensureOnline();
    return {
      installationId: this.installationId,
      environmentClassification: this.environment,
      environmentDeclared: true,
      installationCreatedAt: "2026-12-01T00:00:00Z",
      applicationVersion: "test",
      workspaceSyncProtocolVersion: this.protocol,
      observedAt: "2026-12-07T09:00:00Z",
      operatorWorkspaceFingerprint: this.operator
    };
  }

  async list(since: number) {
    this.ensureOnline();
    this.listCalls += 1;
    this.beforeList?.();
    return {
      installationId: this.installationId,
      since,
      watermark: this.revision,
      operatorWorkspaceFingerprint: this.operator,
      items: [...this.items.values()].filter((item) => item.revision > since).sort((a, b) => a.revision - b.revision)
    };
  }

  async put(itemId: string, change: PersonalWorkspaceChangeRequest): Promise<PersonalWorkspaceChangeResult> {
    this.ensureOnline();
    this.putCalls += 1;
    this.beforePut?.();
    if (this.interruptAfter !== null) {
      if (this.interruptAfter === 0) {
        this.online = false;
        throw new TypeError("Failed to fetch");
      }
      this.interruptAfter -= 1;
    }
    const result = this.apply(itemId, change);
    if (this.dropAcknowledgments > 0 && result.outcome === "applied") {
      this.dropAcknowledgments -= 1;
      throw new TypeError("Failed to fetch (response lost)");
    }
    return result;
  }

  /** Another device edits directly. */
  edit(itemId: string, name: string, content: string | null, deleted = false, kind = "saved-layout") {
    const current = this.items.get(itemId);
    return this.apply(itemId, {
      changeId: `other-${this.revision + 1}`,
      kind,
      baseRevision: current?.revision ?? 0,
      deleted,
      name: deleted ? null : name,
      content: deleted ? null : content,
      deviceId: "device-other",
      expectedInstallationId: this.installationId
    });
  }

  /** Answers this many changes with 400. */
  refuseNext = 0;
  /** Refuses new items past this many, as the real host limits drafts. */
  maxLive = Number.POSITIVE_INFINITY;
  /** Fingerprint of whoever is signed in. */
  operator: string | null = null;

  private apply(itemId: string, change: PersonalWorkspaceChangeRequest): PersonalWorkspaceChangeResult {
    if (this.refuseNext > 0) {
      this.refuseNext -= 1;
      throw Object.assign(new Error("Refused"), { status: 400 });
    }
    if (change.expectedInstallationId !== this.installationId) {
      return { outcome: "wrong-installation", changeId: change.changeId, item: null, watermark: this.revision };
    }
    if (this.operator && change.expectedOperatorFingerprint && change.expectedOperatorFingerprint !== this.operator) {
      return { outcome: "wrong-operator", changeId: change.changeId, item: null, watermark: 0 };
    }
    const current = this.items.get(itemId) ?? null;
    if (this.changes.has(change.changeId)) {
      return { outcome: "already-applied", changeId: change.changeId, item: current, watermark: this.revision };
    }
    const hash = change.deleted ? "deleted" : `${change.name}|${change.content}`;
    if (current && current.contentSha256 === hash) {
      return { outcome: "already-applied", changeId: change.changeId, item: current, watermark: this.revision };
    }
    if (!current && change.deleted) {
      return { outcome: "already-applied", changeId: change.changeId, item: null, watermark: this.revision };
    }
    if (!change.deleted && (!current || current.deleted) && [...this.items.values()].filter((item) => !item.deleted).length >= this.maxLive) {
      throw Object.assign(new Error("Too many items"), { status: 400 });
    }
    const base = change.baseRevision ?? 0;
    if (current ? base !== current.revision : base !== 0) {
      return { outcome: "conflict", changeId: change.changeId, item: current, watermark: this.revision };
    }
    this.revision += 1;
    const item: PersonalWorkspaceItem = {
      itemId,
      kind: change.kind,
      revision: this.revision,
      deleted: change.deleted,
      name: change.deleted ? null : change.name,
      content: change.deleted ? null : change.content,
      contentSha256: hash,
      updatedAt: "2026-12-07T09:00:00Z",
      updatedByDeviceId: change.deviceId
    };
    this.items.set(itemId, item);
    this.changes.set(change.changeId, { itemId });
    return { outcome: "applied", changeId: change.changeId, item, watermark: this.revision };
  }

  private ensureOnline() {
    if (!this.online) {
      throw new TypeError("Failed to fetch");
    }
  }
}

/** Browser storage whose writes to one key can be refused, as a full browser would. */
export function memoryStorage(): Storage & { refuse: string | null } {
  const map = new Map<string, string>();
  return {
    refuse: null as string | null,
    get length() {
      return map.size;
    },
    clear: () => map.clear(),
    getItem: (key: string) => map.get(key) ?? null,
    key: (index: number) => [...map.keys()][index] ?? null,
    removeItem: (key: string) => void map.delete(key),
    setItem(key: string, value: string) {
      if (this.refuse === key) throw new DOMException("full", "QuotaExceededError");
      map.set(key, value);
    }
  };
}
