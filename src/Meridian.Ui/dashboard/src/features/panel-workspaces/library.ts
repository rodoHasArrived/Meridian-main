// Saved panel workspaces and unsaved drafts on this browser, and their exchange with the host.
//
// Saved entries keep the exact text that was saved. A workspace written by a newer version is
// listed, refused on opening, and stored and synced byte for byte.
import {
  dismissCollectionConflicts,
  rebindCollection,
  syncCollection,
  type WorkspaceCollection,
  type WorkspaceSyncRemote,
  type WorkspaceSyncStatus
} from "@/lib/workspace-sync-engine";
import type { HostIdentity } from "@/types/local-first-workspace";
import { MAX_WORKSPACE_CONTENT_LENGTH, decodeWorkspace, encodeWorkspace, type DecodedWorkspace } from "./document";
import type { PanelWorkspaceDocument } from "./model";

export const PANEL_WORKSPACE_KIND = "panel-workspace";
export const PANEL_WORKSPACES_STORAGE_KEY = "meridian.workstation.panel-workspaces.v1";
const DELETIONS_STORAGE_KEY = "meridian.workstation.panel-workspaces.deleted.v1";
const DRAFTS_STORAGE_KEY = "meridian.workstation.panel-workspaces.drafts.v1";
const SYNC_STATE_STORAGE_KEY = "meridian.workstation.panel-workspaces.sync.v1";
export const MAX_SAVED_WORKSPACES = 40;
const MAX_DRAFTS = 8;

export interface SavedWorkspace {
  id: string;
  name: string;
  content: string;
}

export interface WorkspaceDraft {
  id: string;
  content: string;
  /** The saved text this draft was edited from; null for a workspace that was never saved. */
  baseContent: string | null;
}

export type SaveOutcome = "saved" | "changed-elsewhere" | "limit-reached" | "too-large" | "storage-unavailable";

export function browserStorage(): Storage | null {
  try {
    return typeof window === "undefined" ? null : window.localStorage;
  } catch {
    return null;
  }
}

export function newWorkspaceId(): string {
  const random = globalThis.crypto?.randomUUID?.() ?? `${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 12)}`;
  return `workspace-${random}`;
}

// --- Saved entries ----------------------------------------------------------------

export function readSavedWorkspaces(storage: Storage | null = browserStorage()): SavedWorkspace[] {
  return readList(PANEL_WORKSPACES_STORAGE_KEY, storage).flatMap((entry) => {
    const { id, name, content } = entry as Partial<SavedWorkspace>;
    return typeof id === "string" && typeof name === "string" && typeof content === "string" ? [{ id, name, content }] : [];
  });
}

function writeSavedWorkspaces(entries: SavedWorkspace[], storage: Storage | null): boolean {
  return writeList(PANEL_WORKSPACES_STORAGE_KEY, entries, storage);
}

/**
 * Saves a workspace. Refuses when the saved copy is not the one this edit started from, so a change
 * synced in from another device is never replaced without the user deciding to.
 */
export function saveWorkspace(
  document: PanelWorkspaceDocument,
  baseContent: string | null,
  options: { replace?: boolean; storage?: Storage | null } = {}
): { outcome: SaveOutcome; content: string } {
  const storage = options.storage === undefined ? browserStorage() : options.storage;
  const content = encodeWorkspace(document);
  if (content.length > MAX_WORKSPACE_CONTENT_LENGTH) return { outcome: "too-large", content };
  const entries = readSavedWorkspaces(storage);
  const existing = entries.find((entry) => entry.id === document.workspaceId);
  if (!options.replace && (existing?.content ?? null) !== baseContent) {
    return { outcome: "changed-elsewhere", content };
  }
  if (!existing && entries.length >= MAX_SAVED_WORKSPACES) return { outcome: "limit-reached", content };
  const saved = { id: document.workspaceId, name: document.name, content };
  const next = existing ? entries.map((entry) => (entry.id === saved.id ? saved : entry)) : [saved, ...entries];
  return { outcome: writeSavedWorkspaces(next, storage) ? "saved" : "storage-unavailable", content };
}

export function deleteWorkspace(id: string, storage: Storage | null = browserStorage()): void {
  writeSavedWorkspaces(readSavedWorkspaces(storage).filter((entry) => entry.id !== id), storage);
  writeList(DELETIONS_STORAGE_KEY, [...new Set([...readDeletions(storage), id])].slice(-200), storage);
  discardDraft(id, storage);
}

/** Decodes a stored workspace. The entry's own id and name win over the copies inside its text. */
export function openContent(entry: { id: string; name?: string; content: string }): DecodedWorkspace {
  const decoded = decodeWorkspace(entry.content);
  return decoded.document
    ? { ...decoded, document: { ...decoded.document, workspaceId: entry.id, ...(entry.name ? { name: entry.name } : {}) } }
    : decoded;
}

// --- Drafts -------------------------------------------------------------------------

export function readDrafts(storage: Storage | null = browserStorage()): WorkspaceDraft[] {
  return readList(DRAFTS_STORAGE_KEY, storage).flatMap((entry) => {
    const { id, content, baseContent } = entry as Partial<WorkspaceDraft>;
    return typeof id === "string" && typeof content === "string"
      ? [{ id, content, baseContent: typeof baseContent === "string" ? baseContent : null }]
      : [];
  });
}

export function writeDraft(draft: WorkspaceDraft, storage: Storage | null = browserStorage()): boolean {
  return writeList(DRAFTS_STORAGE_KEY, [draft, ...readDrafts(storage).filter((entry) => entry.id !== draft.id)].slice(0, MAX_DRAFTS), storage);
}

export function discardDraft(id: string, storage: Storage | null = browserStorage()): void {
  writeList(DRAFTS_STORAGE_KEY, readDrafts(storage).filter((entry) => entry.id !== id), storage);
}

// --- Host exchange ------------------------------------------------------------------

function panelWorkspaceCollection(storage: Storage | null): WorkspaceCollection {
  return {
    kind: PANEL_WORKSPACE_KIND,
    stateKey: SYNC_STATE_STORAGE_KEY,
    idPrefix: "workspace",
    read: () => readSavedWorkspaces(storage),
    place: ({ id, name, content }) => {
      const entries = readSavedWorkspaces(storage);
      const exists = entries.some((entry) => entry.id === id);
      if (!exists && entries.length >= MAX_SAVED_WORKSPACES) return "full";
      const saved = { id, name, content };
      return writeSavedWorkspaces(exists ? entries.map((entry) => (entry.id === id ? saved : entry)) : [...entries, saved], storage) ? "kept" : "failed";
    },
    hasRoom: () => readSavedWorkspaces(storage).length < MAX_SAVED_WORKSPACES,
    remove: (id) => {
      const entries = readSavedWorkspaces(storage);
      if (entries.some((entry) => entry.id === id)) writeSavedWorkspaces(entries.filter((entry) => entry.id !== id), storage);
    },
    // The text is kept as it is, even when only a newer version can open it.
    parse: (item) => (item.kind === PANEL_WORKSPACE_KIND && !item.deleted && item.name && item.content
      ? { id: item.itemId, name: item.name, content: item.content }
      : null),
    readDeletions: () => readDeletions(storage),
    clearDeletions: (ids) => { writeList(DELETIONS_STORAGE_KEY, readDeletions(storage).filter((id) => !ids.includes(id)), storage); }
  };
}

export function syncPanelWorkspaces(remote: WorkspaceSyncRemote, storage: Storage | null = browserStorage()): Promise<WorkspaceSyncStatus> {
  return syncCollection(panelWorkspaceCollection(storage), { remote, storage });
}

export function bindPanelWorkspacesToHost(host: HostIdentity, storage: Storage | null = browserStorage()): void {
  rebindCollection(SYNC_STATE_STORAGE_KEY, host, storage);
}

export function dismissPanelWorkspaceConflicts(storage: Storage | null = browserStorage()): void {
  dismissCollectionConflicts(SYNC_STATE_STORAGE_KEY, storage);
}

// --- Storage --------------------------------------------------------------------------

function readDeletions(storage: Storage | null): string[] {
  return readList(DELETIONS_STORAGE_KEY, storage).filter((id): id is string => typeof id === "string");
}

function readList(key: string, storage: Storage | null): unknown[] {
  try {
    const parsed: unknown = JSON.parse(storage?.getItem(key) ?? "[]");
    return Array.isArray(parsed) ? parsed.filter((entry) => entry !== null) : [];
  } catch {
    return [];
  }
}

function writeList(key: string, entries: unknown[], storage: Storage | null): boolean {
  if (!storage) return false;
  try {
    if (entries.length === 0) storage.removeItem(key);
    else storage.setItem(key, JSON.stringify(entries));
    return true;
  } catch {
    return false;
  }
}
