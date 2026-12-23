import { describe, expect, it } from "vitest";
import {
  captureLayoutState,
  createUserLayout,
  readUserLayouts,
  removeUserLayout,
  upsertUserLayout,
  writeUserLayouts,
  type SavedLayout
} from "@/lib/saved-layouts";
import {
  WORKSPACE_SYNC_STORAGE_KEY,
  layoutFromItem,
  readSyncState,
  rebindToHost,
  syncSavedLayouts,
  type WorkspaceSyncRemote
} from "@/lib/workspace-sync";
import type {
  HostIdentity,
  PersonalWorkspaceChangeRequest,
  PersonalWorkspaceChangeResult,
  PersonalWorkspaceItem
} from "@/types/local-first-workspace";

// Deterministic synthetic host following the personal-workspace contract of
// FilePersonalWorkspaceStore: host-assigned revisions, revision-checked changes, recorded change
// ids, content convergence, tombstones and installation binding. No clocks, no sleeps.
class SyntheticHost implements WorkspaceSyncRemote {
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
      observedAt: "2026-12-07T09:00:00Z"
    };
  }

  async list(since: number) {
    this.ensureOnline();
    this.listCalls += 1;
    return {
      installationId: this.installationId,
      since,
      watermark: this.revision,
      items: [...this.items.values()].filter((item) => item.revision > since).sort((a, b) => a.revision - b.revision)
    };
  }

  async put(itemId: string, change: PersonalWorkspaceChangeRequest): Promise<PersonalWorkspaceChangeResult> {
    this.ensureOnline();
    this.putCalls += 1;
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
  edit(itemId: string, name: string, content: string | null, deleted = false) {
    const current = this.items.get(itemId);
    return this.apply(itemId, {
      changeId: `other-${this.revision + 1}`,
      kind: "saved-layout",
      baseRevision: current?.revision ?? 0,
      deleted,
      name: deleted ? null : name,
      content: deleted ? null : content,
      deviceId: "device-other",
      expectedInstallationId: this.installationId
    });
  }

  private apply(itemId: string, change: PersonalWorkspaceChangeRequest): PersonalWorkspaceChangeResult {
    if (change.expectedInstallationId !== this.installationId) {
      return { outcome: "wrong-installation", changeId: change.changeId, item: null, watermark: this.revision };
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

function memoryStorage(): Storage {
  const map = new Map<string, string>();
  return {
    get length() {
      return map.size;
    },
    clear: () => map.clear(),
    getItem: (key: string) => map.get(key) ?? null,
    key: (index: number) => [...map.keys()][index] ?? null,
    removeItem: (key: string) => void map.delete(key),
    setItem: (key: string, value: string) => void map.set(key, value)
  } satisfies Storage;
}

let deviceCounter = 0;

/** Deterministic ids, unique per simulated device (real clients use random UUIDs). */
function ids() {
  const deviceTag = `d${++deviceCounter}`;
  let next = 0;
  return (prefix: string) => `${prefix}-${deviceTag}-${++next}`;
}

function layout(id: string, name: string, route: string): SavedLayout {
  return createUserLayout({
    id,
    name,
    state: captureLayoutState({ route, operatingScope: {}, density: "compact", panes: [] })
  })!;
}

function device(host: SyntheticHost) {
  const storage = memoryStorage();
  const generateId = ids();
  return {
    storage,
    sync: () => syncSavedLayouts({ remote: host, storage, generateId, now: () => new Date("2026-12-07T09:00:00Z") }),
    layouts: () => readUserLayouts(storage)
  };
}

describe("saved layout sync", () => {
  it("keeps layouts saved offline and syncs them when the host returns", async () => {
    const host = new SyntheticHost();
    const laptop = device(host);
    host.online = false;

    upsertUserLayout(layout("layout-close", "Month-End Close", "/accounting/reconciliation"), laptop.storage);
    const offline = await laptop.sync();

    expect(offline.mode).toBe("offline");
    expect(offline.pendingCount).toBe(1);
    expect(laptop.layouts().map((entry) => entry.name)).toEqual(["Month-End Close"]);
    expect(host.items.size).toBe(0);

    host.online = true;
    const synced = await laptop.sync();

    expect(synced.mode).toBe("synced");
    expect(synced.pendingCount).toBe(0);
    expect(synced.boundEnvironment).toBe("research");
    expect(host.items.get("layout-close")?.revision).toBe(1);
  });

  it("follows the operator to a second device and propagates deletions", async () => {
    const host = new SyntheticHost();
    const desktop = device(host);
    const laptop = device(host);
    upsertUserLayout(layout("layout-close", "Month-End Close", "/accounting/reconciliation"), desktop.storage);
    await desktop.sync();

    await laptop.sync();
    expect(laptop.layouts()).toEqual([expect.objectContaining({ id: "layout-close", name: "Month-End Close" })]);
    expect(laptop.layouts()[0].state.route).toBe("/accounting/reconciliation");

    removeUserLayout("layout-close", laptop.storage);
    await laptop.sync();
    expect(host.items.get("layout-close")?.deleted).toBe(true);

    await desktop.sync();
    expect(desktop.layouts()).toEqual([]);
  });

  it("keeps both versions when two devices edit the same layout from the same revision", async () => {
    // Fixture B
    const host = new SyntheticHost();
    const desktop = device(host);
    const laptop = device(host);
    upsertUserLayout(layout("layout-watch", "Watch", "/trading/readiness"), desktop.storage);
    await desktop.sync();
    await laptop.sync();

    upsertUserLayout(layout("layout-watch", "Watch", "/trading/readiness?symbol=AAPL"), desktop.storage);
    upsertUserLayout(layout("layout-watch", "Watch", "/trading/readiness?symbol=MSFT"), laptop.storage);
    await desktop.sync();
    const status = await laptop.sync();

    const routes = laptop.layouts().map((entry) => `${entry.name}:${entry.state.route}`).sort();
    expect(routes).toEqual([
      "Watch (conflict copy):/trading/readiness?symbol=MSFT",
      "Watch:/trading/readiness?symbol=AAPL"
    ]);
    expect(status.conflicts).toEqual([expect.objectContaining({ itemId: "layout-watch", kind: "edited-elsewhere" })]);
    const hostRoutes = [...host.items.values()].filter((item) => !item.deleted).map((item) => item.name).sort();
    expect(hostRoutes).toEqual(["Watch", "Watch (conflict copy)"]);
    expect(status.mode).toBe("synced");
  });

  it("keeps an offline edit to a layout another device deleted", async () => {
    const host = new SyntheticHost();
    const laptop = device(host);
    upsertUserLayout(layout("layout-x", "Rates", "/portfolio"), laptop.storage);
    await laptop.sync();

    host.online = false;
    upsertUserLayout(layout("layout-x", "Rates", "/portfolio?view=duration"), laptop.storage);
    await laptop.sync();
    host.online = true;
    host.edit("layout-x", "", null, true);

    const status = await laptop.sync();

    expect(status.conflicts[0]).toEqual(expect.objectContaining({ kind: "deleted-elsewhere" }));
    expect(laptop.layouts().map((entry) => entry.name)).toEqual(["Rates (conflict copy)"]);
    expect(laptop.layouts()[0].state.route).toBe("/portfolio?view=duration");
  });

  it("recovers a lost acknowledgment by resending the identical change, applied once", async () => {
    // Fixture E
    const host = new SyntheticHost();
    const laptop = device(host);
    upsertUserLayout(layout("layout-a", "Alpha", "/strategy"), laptop.storage);
    host.dropAcknowledgments = 1;

    const lost = await laptop.sync();
    expect(lost.mode).toBe("offline");
    expect(host.revision).toBe(1);
    const pending = readSyncState(laptop.storage).outbox[0];
    expect(pending).toEqual(expect.objectContaining({ attempted: true, baseRevision: 0 }));

    const recovered = await laptop.sync();

    expect(recovered.mode).toBe("synced");
    expect(host.revision).toBe(1);
    expect(host.changes.has(pending.changeId)).toBe(true);
    expect(laptop.layouts()).toHaveLength(1);
  });

  it("resumes an interrupted transfer from its durable outbox without duplicates", async () => {
    // Fixture D, at the browser's 40-layout limit: interrupted after 16 accepted changes.
    const host = new SyntheticHost();
    const laptop = device(host);
    const layouts = Array.from({ length: 40 }, (_, index) =>
      layout(`layout-${String(index).padStart(2, "0")}`, `Layout ${index}`, `/data?symbol=S${index}`));
    writeUserLayouts(layouts, laptop.storage);
    host.interruptAfter = 16;

    const interrupted = await laptop.sync();
    expect(interrupted.mode).toBe("offline");
    expect(host.items.size).toBe(16);
    expect(readSyncState(laptop.storage).outbox).toHaveLength(24);

    host.online = true;
    host.interruptAfter = null;
    const resumed = await laptop.sync();

    expect(resumed.mode).toBe("synced");
    expect(host.items.size).toBe(40);
    expect(host.revision).toBe(40);
    expect(new Set([...host.items.values()].map((item) => item.revision)).size).toBe(40);
    expect(laptop.layouts()).toHaveLength(40);
    expect(readSyncState(laptop.storage).watermark).toBe(40);
  });

  it("refuses to sync with a different installation until the operator rebinds", async () => {
    // Fixture G: the browser synced with the production desk; a copied research host now answers.
    const production = new SyntheticHost("inst-production", "production");
    const laptop = device(production);
    upsertUserLayout(layout("layout-close", "Month-End Close", "/accounting"), laptop.storage);
    await laptop.sync();

    const copy = new SyntheticHost("inst-research-copy", "research");
    upsertUserLayout(layout("layout-new", "Scratch", "/strategy"), laptop.storage);
    const changed = await syncSavedLayouts({ remote: copy, storage: laptop.storage, generateId: ids() });

    expect(changed.mode).toBe("host-changed");
    expect(changed.currentHost?.installationId).toBe("inst-research-copy");
    expect(copy.putCalls).toBe(0);
    expect(copy.listCalls).toBe(0);
    expect(readSyncState(laptop.storage).boundInstallationId).toBe("inst-production");

    rebindToHost(await copy.getHostIdentity(), laptop.storage);
    const rebound = await syncSavedLayouts({ remote: copy, storage: laptop.storage, generateId: ids() });

    expect(rebound.mode).toBe("synced");
    expect(copy.items.size).toBe(2);
    expect(production.items.has("layout-new")).toBe(false);
  });

  it("does not exchange layouts with a host speaking another protocol version", async () => {
    const host = new SyntheticHost();
    host.protocol = 2;
    const laptop = device(host);
    upsertUserLayout(layout("layout-a", "Alpha", "/strategy"), laptop.storage);

    const status = await laptop.sync();

    expect(status.mode).toBe("unsupported-host");
    expect(host.putCalls + host.listCalls).toBe(0);
    expect(laptop.layouts()).toHaveLength(1);
  });

  it("ignores host items that are not valid layouts instead of restoring them", async () => {
    const host = new SyntheticHost();
    host.edit("layout-bad", "Tampered", JSON.stringify({ v: 1, token: "not-a-token" }));
    const laptop = device(host);

    const status = await laptop.sync();

    expect(status.mode).toBe("synced");
    expect(laptop.layouts()).toEqual([]);
    // An unreadable remote item is never echoed back as a deletion.
    expect(readSyncState(laptop.storage).outbox).toEqual([]);
  });

  it("starts a fresh sync state when the stored one is unreadable, leaving layouts intact", async () => {
    const host = new SyntheticHost();
    const laptop = device(host);
    upsertUserLayout(layout("layout-a", "Alpha", "/strategy"), laptop.storage);
    laptop.storage.setItem(WORKSPACE_SYNC_STORAGE_KEY, "{ not json");

    const status = await laptop.sync();

    expect(status.mode).toBe("synced");
    expect(host.items.has("layout-a")).toBe(true);
  });

  it("keeps a layout saved while a sync pass is waiting on the host", async () => {
    // Review finding: a pass must not write back its older copy of the layouts.
    const host = new SyntheticHost();
    const laptop = device(host);
    upsertUserLayout(layout("layout-a", "Alpha", "/strategy"), laptop.storage);
    let release!: () => void;
    const gate = new Promise<void>((resolve) => { release = resolve; });
    const slowHost: WorkspaceSyncRemote = {
      getHostIdentity: () => host.getHostIdentity(),
      list: async (since) => { await gate; return host.list(since); },
      put: (itemId, change) => host.put(itemId, change)
    };

    const pass = syncSavedLayouts({ remote: slowHost, storage: laptop.storage, generateId: ids() });
    await Promise.resolve();
    await new Promise((resolve) => setTimeout(resolve, 0));
    upsertUserLayout(layout("layout-b", "Beta", "/portfolio"), laptop.storage);
    release();
    await pass;

    expect(laptop.layouts().map((entry) => entry.id).sort()).toEqual(["layout-a", "layout-b"]);
    await laptop.sync();
    expect(host.items.has("layout-b")).toBe(true);
  });

  it.each(["put", "list"] as const)("keeps a newer save of the same layout made while the host answers a %s", async (slow) => {
    const host = new SyntheticHost();
    const laptop = device(host);
    upsertUserLayout(layout("layout-a", "First", "/strategy"), laptop.storage);
    const slowHost: WorkspaceSyncRemote = {
      getHostIdentity: () => host.getHostIdentity(),
      list: async (since) => { const answer = await host.list(since); if (slow === "list") saveAgain(); return answer; },
      put: async (itemId, change) => { const answer = await host.put(itemId, change); if (slow === "put") saveAgain(); return answer; }
    };
    let saved = false;
    const saveAgain = () => {
      if (saved) return;
      saved = true;
      upsertUserLayout(layout("layout-a", "Second", "/portfolio"), laptop.storage);
    };

    await syncSavedLayouts({ remote: slowHost, storage: laptop.storage, generateId: ids() });
    expect(laptop.layouts().map((entry) => entry.name)).toEqual(["Second"]);
    await laptop.sync();
    expect(host.items.get("layout-a")?.name).toBe("Second");
    expect(laptop.layouts()).toHaveLength(1);
  });

  it("keeps both versions when another device's change arrives over an edit made during the pass", async () => {
    const host = new SyntheticHost();
    const laptop = device(host);
    const desktop = device(host);
    upsertUserLayout(layout("layout-a", "First", "/strategy"), laptop.storage);
    await laptop.sync();
    await desktop.sync();
    upsertUserLayout(layout("layout-a", "From desktop", "/data"), desktop.storage);
    await desktop.sync();
    const slowHost: WorkspaceSyncRemote = {
      getHostIdentity: () => host.getHostIdentity(),
      list: async (since) => {
        const answer = await host.list(since);
        upsertUserLayout(layout("layout-a", "From laptop", "/portfolio"), laptop.storage);
        return answer;
      },
      put: (itemId, change) => host.put(itemId, change)
    };

    await syncSavedLayouts({ remote: slowHost, storage: laptop.storage, generateId: ids() });
    await laptop.sync();
    expect(laptop.layouts().map((entry) => entry.name).sort()).toEqual(["From desktop", "From laptop (conflict copy)"]);
    expect(host.items.get("layout-a")?.name).toBe("From desktop");
  });

  it("does not delete a layout on the host when the local limit evicts it", async () => {
    // Review finding: only a deliberate delete reaches the host.
    const host = new SyntheticHost();
    const laptop = device(host);
    writeUserLayouts(Array.from({ length: 40 }, (_, index) => layout(`layout-${index}`, `L${index}`, `/data?s=${index}`)), laptop.storage);
    await laptop.sync();

    upsertUserLayout(layout("layout-new", "Newest", "/strategy"), laptop.storage);
    const status = await laptop.sync();

    expect(laptop.layouts()).toHaveLength(40);
    const deleted = [...host.items.values()].filter((item) => item.deleted);
    expect(deleted).toEqual([]);
    expect(host.items.has("layout-new")).toBe(true);
    expect(status.hiddenRemoteCount).toBe(1);
  });

  it("keeps the local version of a conflicting layout when the browser is at its limit", async () => {
    const host = new SyntheticHost();
    const desktop = device(host);
    const laptop = device(host);
    writeUserLayouts(Array.from({ length: 40 }, (_, index) => layout(`layout-${index}`, `L${index}`, `/data?s=${index}`)), laptop.storage);
    await laptop.sync();
    await desktop.sync();

    upsertUserLayout(layout("layout-3", "L3", "/data?s=desktop"), desktop.storage);
    await desktop.sync();
    upsertUserLayout(layout("layout-3", "L3", "/data?s=laptop"), laptop.storage);
    const status = await laptop.sync();

    const routes = laptop.layouts().map((entry) => entry.state.route);
    expect(routes).toContain("/data?s=laptop");
    expect(laptop.layouts()).toHaveLength(40);
    expect(status.conflicts[0]?.copyId).not.toBeNull();
    expect([...host.items.values()].some((item) => item.name === "L3 (conflict copy)")).toBe(true);
    expect(layoutFromItem(host.items.get("layout-3")!)?.state.route).toBe("/data?s=desktop");
  });

  it("does not exchange layouts after a different operator signs in on the same browser", async () => {
    const host = new SyntheticHost();
    const laptop = device(host);
    let fingerprint = "op-alice";
    const remote: WorkspaceSyncRemote = {
      getHostIdentity: async () => ({ ...(await host.getHostIdentity()), operatorWorkspaceFingerprint: fingerprint }),
      list: (since) => host.list(since),
      put: (itemId, change) => host.put(itemId, change)
    };
    upsertUserLayout(layout("layout-a", "Alpha", "/strategy"), laptop.storage);
    await syncSavedLayouts({ remote, storage: laptop.storage, generateId: ids() });

    fingerprint = "op-bob";
    upsertUserLayout(layout("layout-b", "Beta", "/portfolio"), laptop.storage);
    const status = await syncSavedLayouts({ remote, storage: laptop.storage, generateId: ids() });

    expect(status.mode).toBe("other-operator");
    expect(host.items.has("layout-b")).toBe(false);
  });

  it("treats a host whose declared classification changed as a different host", async () => {
    const host = new SyntheticHost("inst-same-path", "production");
    const laptop = device(host);
    upsertUserLayout(layout("layout-a", "Alpha", "/strategy"), laptop.storage);
    await laptop.sync();

    host.environment = "research";
    const before = host.putCalls;
    upsertUserLayout(layout("layout-b", "Beta", "/portfolio"), laptop.storage);
    const status = await laptop.sync();

    expect(status.mode).toBe("host-changed");
    expect(host.putCalls).toBe(before);
  });
});
