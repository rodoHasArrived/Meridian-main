// The open workspace: its document, saved copy, draft, and the identities found to be gone.
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  deleteWorkspace,
  discardDraft,
  newWorkspaceId,
  openContent,
  readDrafts,
  readSavedWorkspaces,
  saveWorkspace,
  syncPanelWorkspaces,
  writeDraft,
  type SavedWorkspace,
  type SaveOutcome
} from "./library";
import { encodeWorkspace, type WorkspaceIssue } from "./document";
import type { ContextValues, PanelWorkspaceDocument } from "./model";
import { createWorkspace, setContextValue } from "./operations";
import { findTemplate } from "./catalog";
import { browserLocalStorage, type WorkspaceSyncRemote, type WorkspaceSyncStatus } from "@/lib/workspace-sync-engine";
import { apiWorkspaceSyncRemote } from "@/lib/workspace-sync-remote";

/** A saved workspace that needs a decision before any of its panels load. */
export interface RestoreReview {
  document: PanelWorkspaceDocument;
  baseContent: string | null;
  issues: WorkspaceIssue[];
  /** Saved accounts that are not the one selected in the workstation. */
  otherAccounts: string[];
}

export type WorkspacePhase =
  | { kind: "closed" }
  | { kind: "refused"; id: string; name: string; message: string }
  | { kind: "review"; review: RestoreReview }
  | {
    kind: "open";
    document: PanelWorkspaceDocument;
    /** The saved text this edit started from; null when never saved. */
    baseContent: string | null;
    /** That saved copy as this build writes it, to tell whether anything has changed. */
    cleanContent: string | null;
  };

/** Null when the saved copy needed repair, so the repair itself counts as an unsaved change. */
function cleanContentOf(id: string, baseContent: string | null, storage: Storage | null): string | null {
  if (baseContent === null) return null;
  const name = readSavedWorkspaces(storage).find((entry) => entry.id === id)?.name;
  const decoded = openContent({ id, name, content: baseContent });
  return decoded.document && decoded.status !== "recovered" ? encodeWorkspace(decoded.document) : null;
}

function savedAccounts(document: PanelWorkspaceDocument) {
  return [document.context, ...document.groups.map((group) => group.context), ...document.panels.map((panel) => panel.overrides)]
    .flatMap((context) => (context.account ? [context.account] : []));
}

export interface PanelWorkspaceController {
  phase: WorkspacePhase;
  saved: SavedWorkspace[];
  draftIds: ReadonlySet<string>;
  dirty: boolean;
  stale: ReadonlySet<string>;
  syncStatus: WorkspaceSyncStatus | null;
  syncing: boolean;
  /** True when the browser refused to store the draft, so unsaved work would not survive a reload. */
  draftAtRisk: boolean;
  open(id: string): void;
  close(): void;
  create(templateId: string | null, context?: ContextValues): string;
  acceptReview(choice: "as-saved" | "without-account"): void;
  edit(change: (document: PanelWorkspaceDocument) => PanelWorkspaceDocument): void;
  save(options?: { replace?: boolean }): SaveOutcome;
  saveCopy(name: string): { outcome: SaveOutcome; id: string };
  revert(): void;
  remove(id: string): void;
  reportStale(key: string): void;
  sync(): Promise<void>;
}

export interface PanelWorkspaceOptions {
  /** The account selected in the workstation, compared with the saved one before panels load. */
  shellAccountId?: string | null;
  storage?: Storage | null;
  remote?: WorkspaceSyncRemote | null;
}

export function usePanelWorkspace({ shellAccountId = null, storage = browserLocalStorage(), remote = apiWorkspaceSyncRemote }: PanelWorkspaceOptions = {}): PanelWorkspaceController {
  const [phase, setPhase] = useState<WorkspacePhase>({ kind: "closed" });
  const [saved, setSaved] = useState<SavedWorkspace[]>(() => readSavedWorkspaces(storage));
  const [draftIds, setDraftIds] = useState<ReadonlySet<string>>(() => new Set(readDrafts(storage).map((draft) => draft.id)));
  const [stale, setStale] = useState<ReadonlySet<string>>(new Set());
  const [syncStatus, setSyncStatus] = useState<WorkspaceSyncStatus | null>(null);
  const [syncing, setSyncing] = useState(false);
  const [draftAtRisk, setDraftAtRisk] = useState(false);
  const syncInFlight = useRef(false);
  const syncAgain = useRef(false);
  const phaseRef = useRef(phase);
  phaseRef.current = phase;

  const refreshLists = useCallback(() => {
    setSaved(readSavedWorkspaces(storage));
    setDraftIds(new Set(readDrafts(storage).map((draft) => draft.id)));
  }, [storage]);

  const sync = useCallback(async () => {
    if (!remote) return;
    if (syncInFlight.current) {
      syncAgain.current = true;
      return;
    }
    syncInFlight.current = true;
    setSyncing(true);
    try {
      do {
        syncAgain.current = false;
        setSyncStatus(await syncPanelWorkspaces(remote, storage));
        refreshLists();
      } while (syncAgain.current);
    } finally {
      syncInFlight.current = false;
      setSyncing(false);
    }
  }, [refreshLists, remote, storage]);

  useEffect(() => { void sync(); }, [sync]);

  const enter = useCallback((document: PanelWorkspaceDocument, baseContent: string | null) => {
    setStale(new Set());
    setPhase({ kind: "open", document, baseContent, cleanContent: cleanContentOf(document.workspaceId, baseContent, storage) });
  }, [storage]);

  const open = useCallback((id: string) => {
    const entry = readSavedWorkspaces(storage).find((candidate) => candidate.id === id) ?? null;
    const draft = readDrafts(storage).find((candidate) => candidate.id === id) ?? null;
    if (!entry && !draft) {
      setPhase({ kind: "refused", id, name: "Workspace", message: "This workspace is not saved on this browser. It may have been deleted, or it has not synced yet." });
      return;
    }
    const usingDraft = draft !== null && draft.content !== entry?.content;
    const decoded = usingDraft ? openContent({ id, content: draft.content }) : openContent(entry!);
    if (!decoded.document) {
      setPhase({ kind: "refused", id, name: entry?.name ?? "Workspace", message: decoded.issues[0]?.message ?? "This workspace could not be opened." });
      return;
    }
    // The saved text a draft came from, so saving still notices a newer copy from another device.
    const baseContent = usingDraft ? draft.baseContent : entry!.content;
    const otherAccounts = shellAccountId
      ? [...new Set(savedAccounts(decoded.document).filter((account) => account.id !== shellAccountId.toLowerCase()).map((account) => account.label))]
      : [];
    if (decoded.issues.length > 0 || otherAccounts.length > 0) {
      setPhase({ kind: "review", review: { document: decoded.document, baseContent, issues: decoded.issues, otherAccounts } });
    } else {
      enter(decoded.document, baseContent);
    }
  }, [enter, shellAccountId, storage]);

  const persistDraft = useCallback((document: PanelWorkspaceDocument, baseContent: string | null, cleanContent: string | null) => {
    const content = encodeWorkspace(document);
    if (content === cleanContent) {
      discardDraft(document.workspaceId, storage);
      setDraftAtRisk(false);
    } else {
      setDraftAtRisk(!writeDraft({ id: document.workspaceId, content, baseContent }, storage));
    }
    setDraftIds(new Set(readDrafts(storage).map((draft) => draft.id)));
  }, [storage]);

  // Every edit is kept as a draft, so a reload or crash loses nothing that was not saved.
  useEffect(() => {
    if (phase.kind === "open") persistDraft(phase.document, phase.baseContent, phase.cleanContent);
  }, [persistDraft, phase]);

  const create = useCallback((templateId: string | null, context: ContextValues = {}) => {
    const template = findTemplate(templateId);
    const document = createWorkspace({ workspaceId: newWorkspaceId(), name: template?.name ?? "New workspace", template, context });
    enter(document, null);
    return document.workspaceId;
  }, [enter]);

  const acceptReview = useCallback((choice: "as-saved" | "without-account") => {
    const current = phaseRef.current;
    if (current.kind !== "review") return;
    let { document } = current.review;
    if (choice === "without-account") {
      document = setContextValue(document, { kind: "workspace" }, "account", null);
      for (const group of document.groups) document = setContextValue(document, { kind: "group", groupId: group.id }, "account", null);
      for (const panel of document.panels) document = setContextValue(document, { kind: "panel", panelId: panel.id }, "account", null);
    }
    enter(document, current.review.baseContent);
  }, [enter]);

  const edit = useCallback((change: (document: PanelWorkspaceDocument) => PanelWorkspaceDocument) => {
    setPhase((current) => {
      if (current.kind !== "open") return current;
      const document = change(current.document);
      return document === current.document ? current : { ...current, document };
    });
  }, []);

  const store = useCallback((document: PanelWorkspaceDocument, baseContent: string | null, replace: boolean) => {
    const result = saveWorkspace(document, baseContent, { replace, storage });
    if (result.outcome === "saved") {
      discardDraft(document.workspaceId, storage);
      setPhase({ kind: "open", document, baseContent: result.content, cleanContent: result.content });
      refreshLists();
      void sync();
    }
    return result.outcome;
  }, [refreshLists, storage, sync]);

  const save = useCallback((options: { replace?: boolean } = {}) => {
    const current = phaseRef.current;
    return current.kind === "open" ? store(current.document, current.baseContent, options.replace ?? false) : "storage-unavailable";
  }, [store]);

  const saveCopy = useCallback((name: string) => {
    const current = phaseRef.current;
    const id = newWorkspaceId();
    if (current.kind !== "open") return { outcome: "storage-unavailable" as const, id };
    const outcome = store({ ...current.document, workspaceId: id, name }, null, false);
    if (outcome === "saved") {
      // The edits now live in the copy, so the original goes back to its saved state.
      discardDraft(current.document.workspaceId, storage);
      refreshLists();
    }
    return { outcome, id };
  }, [refreshLists, storage, store]);

  const revert = useCallback(() => {
    const current = phaseRef.current;
    if (current.kind !== "open") return;
    discardDraft(current.document.workspaceId, storage);
    refreshLists();
    if (current.baseContent === null) setPhase({ kind: "closed" });
    else open(current.document.workspaceId);
  }, [open, refreshLists, storage]);

  const remove = useCallback((id: string) => {
    deleteWorkspace(id, storage);
    refreshLists();
    const current = phaseRef.current;
    if (current.kind === "open" && current.document.workspaceId === id) setPhase({ kind: "closed" });
    void sync();
  }, [refreshLists, storage, sync]);

  const reportStale = useCallback((key: string) => {
    setStale((current) => (current.has(key) ? current : new Set([...current, key])));
  }, []);

  const close = useCallback(() => setPhase({ kind: "closed" }), []);
  const dirty = useMemo(
    () => phase.kind === "open" && encodeWorkspace(phase.document) !== phase.cleanContent,
    [phase]
  );

  return {
    phase, saved, draftIds, dirty, stale, syncStatus, syncing, draftAtRisk,
    open, close, create, acceptReview, edit, save, saveCopy, revert, remove, reportStale, sync
  };
}
