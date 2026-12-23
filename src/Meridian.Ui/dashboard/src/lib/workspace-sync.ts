// Local-first sync of the operator's saved layouts with their Meridian host. This file says how
// layouts are stored on this browser; the revision protocol (outbox, checkpoints, conflict copies,
// host binding) is `workspace-sync-engine.ts`, shared with the Strategy Builder's drafts and panel workspaces.
import {
  MAX_LAYOUT_DESCRIPTION_LENGTH,
  MAX_LAYOUT_NAME_LENGTH,
  MAX_SAVED_LAYOUTS,
  clearLayoutDeletions,
  decodeLayoutStateToken,
  encodeLayoutStateToken,
  readLayoutDeletions,
  readUserLayouts,
  writeUserLayouts,
  type SavedLayout
} from "@/lib/saved-layouts";
import {
  browserLocalStorage,
  defaultId,
  dismissCollectionConflicts,
  readCollectionState,
  rebindCollection,
  syncCollection,
  type GenerateId,
  type SyncRecord,
  type WorkspaceCollection,
  type WorkspaceSyncRemote,
  type WorkspaceSyncState,
  type WorkspaceSyncStatus
} from "@/lib/workspace-sync-engine";
import type { HostIdentity, PersonalWorkspaceItem } from "@/types/local-first-workspace";

export type { ConflictNotice, WorkspaceSyncRemote, WorkspaceSyncStatus } from "@/lib/workspace-sync-engine";

export const WORKSPACE_SYNC_STORAGE_KEY = "meridian.workstation.workspace-sync.v1";
const SAVED_LAYOUT_KIND = "saved-layout";

export interface WorkspaceSyncDeps {
  remote: WorkspaceSyncRemote;
  storage?: Storage | null;
  now?: () => Date;
  generateId?: GenerateId;
}

// --- Layout <-> item ----------------------------------------------------------

/** The opaque content the host holds for a layout: its envelope token and description. */
function layoutContent(layout: SavedLayout): string | null {
  const token = encodeLayoutStateToken(layout.state);
  return token ? JSON.stringify({ v: 1, token, description: layout.description }) : null;
}

/** Rebuild a layout from a host item, or null when the content is not a valid layout. */
export function layoutFromItem(item: PersonalWorkspaceItem): SavedLayout | null {
  return item.deleted || item.kind !== SAVED_LAYOUT_KIND ? null : parseLayout(item.itemId, item.name, item.content);
}

function parseLayout(id: string, name: string | null | undefined, content: string | null | undefined): SavedLayout | null {
  if (!name || !content) {
    return null;
  }
  try {
    const parsed = JSON.parse(content) as { v?: unknown; token?: unknown; description?: unknown };
    if (parsed?.v !== 1 || typeof parsed.token !== "string") {
      return null;
    }
    const state = decodeLayoutStateToken(parsed.token);
    if (!state) {
      return null;
    }
    return {
      id,
      name: name.trim().slice(0, MAX_LAYOUT_NAME_LENGTH),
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

function toRecord(layout: SavedLayout): SyncRecord | null {
  const content = layoutContent(layout);
  return content ? { id: layout.id, name: layout.name, content } : null;
}

function layoutCollection(storage: Storage | null): WorkspaceCollection {
  return {
    kind: SAVED_LAYOUT_KIND,
    stateKey: WORKSPACE_SYNC_STORAGE_KEY,
    idPrefix: "layout",
    read: () => readUserLayouts(storage).map(toRecord).filter((record): record is SyncRecord => record !== null),
    place: (record) => {
      const layout = parseLayout(record.id, record.name, record.content);
      const layouts = readUserLayouts(storage);
      const index = layouts.findIndex((entry) => entry.id === record.id);
      if (!layout) {
        return "failed";
      }
      if (index < 0 && layouts.length >= MAX_SAVED_LAYOUTS) {
        return "full";
      }
      return writeUserLayouts(index < 0 ? [...layouts, layout] : layouts.map((entry) => (entry.id === layout.id ? layout : entry)), storage) ? "kept" : "failed";
    },
    hasRoom: () => readUserLayouts(storage).length < MAX_SAVED_LAYOUTS,
    remove: (id) => {
      const layouts = readUserLayouts(storage);
      if (layouts.some((entry) => entry.id === id)) {
        writeUserLayouts(layouts.filter((entry) => entry.id !== id), storage);
      }
    },
    parse: (item) => {
      const layout = layoutFromItem(item);
      return layout ? toRecord(layout) : null;
    },
    readDeletions: () => readLayoutDeletions(storage),
    clearDeletions: (ids) => clearLayoutDeletions(ids, storage)
  };
}

// --- Sync ---------------------------------------------------------------------

export function readSyncState(storage: Storage | null, generateId: GenerateId = defaultId): WorkspaceSyncState {
  return readCollectionState(WORKSPACE_SYNC_STORAGE_KEY, storage, generateId);
}

/** One sync pass for the saved layouts. Never throws; the returned status says what happened. */
export function syncSavedLayouts(deps: WorkspaceSyncDeps): Promise<WorkspaceSyncStatus> {
  const storage = deps.storage === undefined ? browserLocalStorage() : deps.storage;
  return syncCollection(layoutCollection(storage), { ...deps, storage });
}

/** The operator chose to use a different installation for these layouts. Nothing is deleted on either side. */
export function rebindToHost(host: HostIdentity, storage: Storage | null = browserLocalStorage(), generateId: GenerateId = defaultId): void {
  rebindCollection(WORKSPACE_SYNC_STORAGE_KEY, host, storage, generateId);
}

export function dismissConflictNotices(storage: Storage | null = browserLocalStorage()): void {
  dismissCollectionConflicts(WORKSPACE_SYNC_STORAGE_KEY, storage);
}

/** Plain-language summary of a sync status for saved layouts, or another collection's plural noun. */
export function describeSyncStatus(status: WorkspaceSyncStatus, noun = "layouts"): string {
  const host = status.boundEnvironment ? `${status.boundEnvironment} host` : "host";
  switch (status.mode) {
    case "synced":
      if (status.refusedCount > 0) {
        return `Synced with your ${host}, except ${status.refusedCount} it refused, kept on this browser only.`;
      }
      return status.hiddenRemoteCount > 0
        ? `Synced with your ${host}. ${status.hiddenRemoteCount} more saved on the host than this browser keeps.`
        : `Synced with your ${host}.`;
    case "pending":
      return `${status.pendingCount} change${status.pendingCount === 1 ? "" : "s"} saved here, waiting to sync with your ${host}.`;
    case "offline":
      return status.pendingCount > 0
        ? `Host unreachable. ${status.pendingCount} change${status.pendingCount === 1 ? "" : "s"} saved on this browser will sync when it returns.`
        : `Host unreachable. ${noun[0].toUpperCase()}${noun.slice(1)} are saved on this browser.`;
    case "host-changed":
      return `This host is a different installation (${status.currentHost?.environmentClassification ?? "unclassified"}) from the one these ${noun} sync with. Nothing was sent.`;
    case "other-operator":
      return `A different operator is signed in from the one these ${noun} sync for. Nothing was sent or received.`;
    case "unsupported-host":
      return `This host speaks a different workspace sync version. ${noun[0].toUpperCase()}${noun.slice(1)} stay on this browser.`;
    case "signed-out":
      return `Your session has ended. ${noun[0].toUpperCase()}${noun.slice(1)} stay on this browser until you sign in again.`;
    case "storage-full":
      return `This browser has no room to finish a sync, so some ${noun} may differ from your other devices. Clear site data you no longer need.`;
    case "unavailable":
      return `${noun[0].toUpperCase()}${noun.slice(1)} sync is not available on this host. ${noun[0].toUpperCase()}${noun.slice(1)} stay on this browser.`;
  }
}
