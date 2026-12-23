import { beforeEach, describe, expect, it } from "vitest";
import type { WorkspaceSyncRemote } from "@/lib/workspace-sync";
import type { PersonalWorkspaceItem } from "@/types/local-first-workspace";
import { deleteWorkspace, readDrafts, readSavedWorkspaces, saveWorkspace, syncPanelWorkspaces, writeDraft } from "./library";
import { createWorkspace } from "./operations";

/** One browser. Two of these share a host. */
class Device implements Storage {
  private readonly values = new Map<string, string>();
  full = false;
  get length() { return this.values.size; }
  clear() { this.values.clear(); }
  getItem(key: string) { return this.values.get(key) ?? null; }
  key(index: number) { return [...this.values.keys()][index] ?? null; }
  removeItem(key: string) { this.values.delete(key); }
  setItem(key: string, value: string) {
    if (this.full) throw new DOMException("full", "QuotaExceededError");
    this.values.set(key, value);
  }
}

type Remote = WorkspaceSyncRemote & { items: Map<string, PersonalWorkspaceItem> };

/** The host's revision rules: a change applies only to the revision it was made from. */
function host(): Remote {
  const items = new Map<string, PersonalWorkspaceItem>();
  let revision = 0;
  return {
    items,
    getHostIdentity: async () => ({
      installationId: "installation-1", environmentClassification: "development", environmentDeclared: true, clonedFromInstallationId: null,
      installationCreatedAt: "2026-01-01T00:00:00Z", applicationVersion: "1", workspaceSyncProtocolVersion: 1, observedAt: "2026-01-01T00:00:00Z", operatorKey: "operator-1"
    }),
    list: async () => ({ installationId: "installation-1", since: 0, watermark: revision, items: [...items.values()] }),
    put: async (itemId, change) => {
      const current = items.get(itemId) ?? null;
      const applies = (current?.revision ?? 0) === (change.baseRevision ?? 0);
      if (applies) {
        items.set(itemId, {
          itemId, kind: change.kind, revision: ++revision, deleted: change.deleted, name: change.name ?? null, content: change.content ?? null,
          contentSha256: "sha", updatedAt: "2026-01-01T00:00:00Z", updatedByDeviceId: null
        });
      }
      return { outcome: applies ? "applied" : "conflict", changeId: change.changeId, item: items.get(itemId) ?? null, watermark: revision };
    }
  };
}

const workspace = (name: string) => createWorkspace({ workspaceId: "ws", name });
const names = (device: Device) => readSavedWorkspaces(device).map((entry) => entry.name).sort();
const save = (device: Device, name: string) => saveWorkspace(workspace(name), readSavedWorkspaces(device).find((entry) => entry.id === "ws")?.content ?? null, { storage: device }).outcome;

let first: Device;
let second: Device;
let remote: Remote;

beforeEach(async () => {
  [first, second, remote] = [new Device(), new Device(), host()];
  save(first, "One");
  await syncPanelWorkspaces(remote, first);
  await syncPanelWorkspaces(remote, second);
});

describe("saved panel workspaces", () => {
  it("reach another device unchanged", () => {
    expect(readSavedWorkspaces(second)).toEqual(readSavedWorkspaces(first));
    expect([...remote.items.values()][0].kind).toBe("panel-workspace");
  });

  it("are kept as two when edited in two places", async () => {
    save(first, "From first");
    save(second, "From second");
    await syncPanelWorkspaces(remote, first);
    const status = await syncPanelWorkspaces(remote, second);
    await syncPanelWorkspaces(remote, first);
    expect(status.conflicts).toHaveLength(1);
    expect(names(second)).toHaveLength(2);
    expect(names(second)).toContain("From first");
    expect(names(first)).toEqual(names(second));
  });

  it("are not brought back once deleted everywhere", async () => {
    deleteWorkspace("ws", first);
    await syncPanelWorkspaces(remote, first);
    await syncPanelWorkspaces(remote, second);
    await syncPanelWorkspaces(remote, first);
    expect(names(first)).toEqual([]);
    expect(names(second)).toEqual([]);
  });

  it("from a newer version are stored and sent on byte for byte", async () => {
    const content = "{\"schemaVersion\":9,\"workspaceId\":\"ws\",\"later\":true}";
    const item = remote.items.get("ws")!;
    remote.items.set("ws", { ...item, revision: item.revision + 1, content });
    await syncPanelWorkspaces(remote, first);
    await syncPanelWorkspaces(remote, first);
    expect(readSavedWorkspaces(first)[0].content).toBe(content);
    expect(remote.items.get("ws")!.revision).toBe(item.revision + 1);
  });

  it("refuse a save over a copy that moved on, and a save this browser cannot store", () => {
    expect(saveWorkspace(workspace("Late"), null, { storage: first }).outcome).toBe("changed-elsewhere");
    expect(names(first)).toEqual(["One"]);
    first.full = true;
    expect(save(first, "Two")).toBe("storage-unavailable");
    expect(writeDraft({ id: "ws", content: "x", baseContent: null }, first)).toBe(false);
  });

  it("survive damaged storage", () => {
    first.setItem("meridian.workstation.panel-workspaces.v1", "{damaged");
    first.setItem("meridian.workstation.panel-workspaces.drafts.v1", "[null,{\"id\":3}]");
    expect(readSavedWorkspaces(first)).toEqual([]);
    expect(readDrafts(first)).toEqual([]);
  });
});
